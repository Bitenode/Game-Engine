#nullable enable
using System;
using Avalonia.Media;
using Game_Engine.Core.Input;

namespace Game_Engine.Core.Component.UI
{
    /// <summary>
    /// Fixed screen-center crosshair for FPS / survival aim. On Xbox UWP, optionally hides
    /// the free stick pointer so aiming uses the reticle + right stick, not a floating cursor.
    /// Builds its own reticle children if missing. Prefab: <c>Standard Assets/Prefabs/UI/Crosshair.prefab</c>.
    /// </summary>
    [ComponentCategory("UI")]
    [Require(typeof(RectTransform))]
    public sealed class CrosshairController : Behavior
    {
        public const string ReticleName = "Reticle";

        [Persist] public float Size { get; set; } = 28f;
        [Persist] public float Thickness { get; set; } = 3f;
        [Persist] public float Gap { get; set; } = 6f;
        [Persist] public float DotSize { get; set; } = 3f;
        [Persist] public Color Color { get; set; } = Color.FromArgb(0xE0, 0xF2, 0xF5, 0xFA);
        [Persist] public bool ShowDot { get; set; } = true;
        [Persist] public bool Visible { get; set; } = true;

        /// <summary>
        /// When true, asks the host to hide the free-form Xbox pointer while this crosshair is active.
        /// </summary>
        [Persist] public bool HideFreePointerOnConsole { get; set; } = true;

        Canvas? _canvas;
        GameObject? _reticle;
        bool _pointerHeld;

        public override void Start()
        {
            EnsureBuilt();
            ApplyVisuals();
            if (HideFreePointerOnConsole && Visible && IsActiveAndEnabled)
                HoldGameplayPointer();
        }

        public override void OnEnable()
        {
            base.OnEnable();
            if (HideFreePointerOnConsole && Visible)
                HoldGameplayPointer();
        }

        public override void OnDisable()
        {
            ReleaseGameplayPointer();
            base.OnDisable();
        }

        public override void OnDestroy()
        {
            ReleaseGameplayPointer();
            base.OnDestroy();
        }

        public override void Update()
        {
            if (_reticle == null)
                EnsureBuilt();
            ApplyVisuals();
        }

        public void SetVisible(bool visible)
        {
            Visible = visible;
            ApplyVisuals();
            if (!HideFreePointerOnConsole) return;
            if (visible && IsActiveAndEnabled) HoldGameplayPointer();
            else ReleaseGameplayPointer();
        }

        public void EnsureBuilt()
        {
            var root = gameObject;
            if (root == null) return;

            _canvas = GetComponent<Canvas>();
            if (_canvas == null)
            {
                _canvas = root.AddBehavior<Canvas>();
                _canvas.RenderMode = CanvasRenderMode.ScreenSpaceOverlay;
                _canvas.SortOrder = 100;
                _canvas.ScaleMode = CanvasScaleMode.ScaleWithScreenSize;
                _canvas.ReferenceResolutionX = 1920;
                _canvas.ReferenceResolutionY = 1080;
            }

            var rootRt = GetComponent<RectTransform>() ?? root.AddBehavior<RectTransform>();
            rootRt.AnchorMinX = 0f; rootRt.AnchorMinY = 0f;
            rootRt.AnchorMaxX = 1f; rootRt.AnchorMaxY = 1f;
            rootRt.PivotX = 0.5f; rootRt.PivotY = 0.5f;
            rootRt.AnchoredPositionX = 0f; rootRt.AnchoredPositionY = 0f;
            rootRt.SizeDeltaX = 0f; rootRt.SizeDeltaY = 0f;

            _reticle = FindChild(root, ReticleName);
            if (_reticle == null)
            {
                _reticle = new GameObject(ReticleName);
                root.AddChild(_reticle);
            }

            var reticleRt = BehaviorOf<RectTransform>(_reticle) ?? _reticle.AddBehavior<RectTransform>();
            reticleRt.AnchorMinX = 0.5f; reticleRt.AnchorMinY = 0.5f;
            reticleRt.AnchorMaxX = 0.5f; reticleRt.AnchorMaxY = 0.5f;
            reticleRt.PivotX = 0.5f; reticleRt.PivotY = 0.5f;
            reticleRt.AnchoredPositionX = 0f;
            reticleRt.AnchoredPositionY = 0f;
            reticleRt.SizeDeltaX = 64f;
            reticleRt.SizeDeltaY = 64f;

            EnsureStub(_reticle, "Left");
            EnsureStub(_reticle, "Right");
            EnsureStub(_reticle, "Up");
            EnsureStub(_reticle, "Down");
            EnsureStub(_reticle, "Dot");
            ApplyVisuals();
        }

        void ApplyVisuals()
        {
            if (_reticle == null) return;
            _reticle.Enabled = Visible;

            float size = MathF.Max(4f, Size);
            float thick = MathF.Max(1f, Thickness);
            float gap = MathF.Max(0f, Gap);
            float arm = MathF.Max(1f, (size - gap) * 0.5f);
            float mid = (gap * 0.5f) + (arm * 0.5f);

            PlaceStub("Left", -mid, 0f, arm, thick);
            PlaceStub("Right", mid, 0f, arm, thick);
            PlaceStub("Up", 0f, mid, thick, arm);
            PlaceStub("Down", 0f, -mid, thick, arm);

            float d = MathF.Max(0f, DotSize);
            bool showDot = Visible && ShowDot && d > 0.5f;
            PlaceStub("Dot", 0f, 0f, d, d, showDot);
        }

        void PlaceStub(string name, float x, float y, float w, float h, bool enabled = true)
        {
            if (_reticle == null) return;
            var go = FindChild(_reticle, name);
            if (go == null) return;
            go.Enabled = Visible && enabled;
            var rt = BehaviorOf<RectTransform>(go);
            if (rt != null)
            {
                rt.AnchoredPositionX = x;
                rt.AnchoredPositionY = y;
                rt.SizeDeltaX = w;
                rt.SizeDeltaY = h;
            }
            var img = BehaviorOf<UIImage>(go);
            if (img != null)
            {
                img.Color = Color;
                img.Opacity = (Visible && enabled) ? (Color.A / 255f) : 0f;
                img.Raycastable = false;
            }
        }

        static void EnsureStub(GameObject parent, string name)
        {
            var go = FindChild(parent, name);
            if (go == null)
            {
                go = new GameObject(name);
                parent.AddChild(go);
            }
            var rt = BehaviorOf<RectTransform>(go) ?? go.AddBehavior<RectTransform>();
            rt.AnchorMinX = 0.5f; rt.AnchorMinY = 0.5f;
            rt.AnchorMaxX = 0.5f; rt.AnchorMaxY = 0.5f;
            rt.PivotX = 0.5f; rt.PivotY = 0.5f;
            var img = BehaviorOf<UIImage>(go) ?? go.AddBehavior<UIImage>();
            img.Raycastable = false;
        }

        void HoldGameplayPointer()
        {
            if (_pointerHeld) return;
            GameplayPointer.RequestGameplayAim();
            _pointerHeld = true;
        }

        void ReleaseGameplayPointer()
        {
            if (!_pointerHeld) return;
            GameplayPointer.RequestMenuPointer();
            _pointerHeld = false;
        }

        static GameObject? FindChild(GameObject? parent, string name)
        {
            if (parent == null) return null;
            foreach (var child in parent.Children)
            {
                if (child.Name == name) return child;
                var found = FindChild(child, name);
                if (found != null) return found;
            }
            return null;
        }

        static T? BehaviorOf<T>(GameObject? go) where T : Behavior
        {
            if (go == null) return null;
            foreach (var b in go.Behaviors)
                if (b is T typed) return typed;
            return null;
        }
    }
}
