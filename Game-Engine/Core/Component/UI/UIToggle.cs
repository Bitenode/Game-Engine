#nullable enable
using System;
using Avalonia.Media;
using Game_Engine.Core.Events;

namespace Game_Engine.Core.Component.UI
{
    /// <summary>
    /// UI Toggle element — a checkbox/toggle that switches between on and off states.
    /// Renders a background box and a checkmark indicator.
    /// </summary>
    [ComponentCategory("UI")]
    [Require(typeof(RectTransform))]
    public sealed class UIToggle : UIElement
    {
        /// <summary>Whether the toggle is currently on.</summary>
        [Persist, HideInInspector] public bool IsOn
        {
            get => _isOn;
            set
            {
                if (_isOn != value)
                {
                    _isOn = value;
                    try { OnValueChanged?.Invoke(_isOn); }
                    catch (Exception ex) { Log.Error(ex, "UIToggle.OnValueChanged"); }
                    // Scene loads and edit-mode Inspector changes run before Start; don't fire wired calls then.
                    if (_started)
                    {
                        _onValueChangedEvent.Owner = gameObject;
                        _onValueChangedEvent.Invoke(_isOn);
                    }
                }
            }
        }
        private bool _isOn = false;
        private bool _started;

        /// <summary>Inspector-wired listeners; Dynamic listeners receive the new state.</summary>
        [Persist] public EngineEvent<bool> OnValueChangedEvent
        {
            get => _onValueChangedEvent;
            set => _onValueChangedEvent = value ?? new EngineEvent<bool>();
        }
        private EngineEvent<bool> _onValueChangedEvent = new();

        /// <summary>Change the state without raising <see cref="OnValueChanged"/> or <see cref="OnValueChangedEvent"/>.</summary>
        public void SetIsOnWithoutNotify(bool value) => _isOn = value;

        public override void OnEnable()
        {
            base.OnEnable();
            Focusable = true;
        }

        public override void Start()
        {
            base.Start();
            _started = true;
        }

        /// <summary>Whether the toggle can be interacted with.</summary>
        [Persist, HideInInspector] public bool Interactable { get; set; } = true;

        // ── Colors ──
        /// <summary>Background color when off.</summary>
        [Persist, HideInInspector] public Color BackgroundColor { get; set; } = Color.FromRgb(0x50, 0x50, 0x50);
        /// <summary>Background color when on.</summary>
        [Persist, HideInInspector] public Color ActiveColor { get; set; } = Color.FromRgb(0x40, 0xA0, 0xFF);
        /// <summary>Checkmark/indicator color.</summary>
        [Persist, HideInInspector] public Color CheckmarkColor { get; set; } = Colors.White;

        /// <summary>When alpha &gt; 0 and the toggle is interactable, blended over the background while hovered.</summary>
        [Persist, HideInInspector] public Color HoverBackgroundColor { get; set; } = Color.FromArgb(0, 255, 255, 255);

        /// <summary>Inset of the checkmark relative to the toggle box (0-0.5).</summary>
        [Persist, HideInInspector, Range(0f, 0.5f)] public float CheckmarkInset { get; set; } = 0.15f;

        /// <summary>Fired when the toggle value changes.</summary>
        public event Action<bool>? OnValueChanged;

        // ── Pointer interaction ──

        public override void OnPointerClick()
        {
            if (!Interactable) return;
            IsOn = !IsOn;
        }

        public override UIDrawData GetDrawData(in RectTransform.Rect rect)
        {
            if (_quadBuffer.Length < 2) _quadBuffer = new UIQuad[2];

            int qi = 0;

            // Background box
            var bgColor = _isOn ? ActiveColor : BackgroundColor;
            if (Interactable && IsPointerOver && HoverBackgroundColor.A > 0)
            {
                float t = HoverBackgroundColor.A / 255f;
                bgColor = LerpRgb(bgColor, HoverBackgroundColor, Math.Clamp(t, 0f, 1f));
            }

            float bgA = bgColor.A / 255f * Opacity;
            _quadBuffer[qi++] = new UIQuad
            {
                X0 = rect.X, Y0 = rect.Y,
                X1 = rect.X + rect.Width, Y1 = rect.Y + rect.Height,
                U0 = 0, V0 = 0, U1 = 1, V1 = 1,
                R = bgColor.R / 255f, G = bgColor.G / 255f, B = bgColor.B / 255f, A = bgA,
                TextureHandle = 0, IsSDF = false
            };

            // Checkmark (visible when on) — a smaller square inside the toggle
            if (_isOn)
            {
                float inset = Math.Clamp(CheckmarkInset, 0f, 0.45f);
                float ix = rect.Width * inset;
                float iy = rect.Height * inset;
                float cmA = CheckmarkColor.A / 255f * Opacity;

                _quadBuffer[qi++] = new UIQuad
                {
                    X0 = rect.X + ix, Y0 = rect.Y + iy,
                    X1 = rect.X + rect.Width - ix, Y1 = rect.Y + rect.Height - iy,
                    U0 = 0, V0 = 0, U1 = 1, V1 = 1,
                    R = CheckmarkColor.R / 255f, G = CheckmarkColor.G / 255f, B = CheckmarkColor.B / 255f, A = cmA,
                    TextureHandle = 0, IsSDF = false
                };
            }

            return new UIDrawData { QuadCount = qi, Quads = _quadBuffer };
        }

        static Color LerpRgb(Color a, Color b, float t)
        {
            t = Math.Clamp(t, 0f, 1f);
            byte R = (byte)Math.Clamp(a.R + (b.R - a.R) * t, 0f, 255f);
            byte G = (byte)Math.Clamp(a.G + (b.G - a.G) * t, 0f, 255f);
            byte Bc = (byte)Math.Clamp(a.B + (b.B - a.B) * t, 0f, 255f);
            byte A = (byte)Math.Clamp(a.A + (b.A - a.A) * t, 0f, 255f);
            return Color.FromArgb(A, R, G, Bc);
        }
    }
}
