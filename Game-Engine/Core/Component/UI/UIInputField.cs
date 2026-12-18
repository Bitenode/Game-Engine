#nullable enable
using System;
using System.Collections.Generic;
using Avalonia.Media;

namespace Game_Engine.Core.Component.UI
{
    /// <summary>Content type restrictions for an input field.</summary>
    public enum InputFieldContentType
    {
        Standard,
        IntegerNumber,
        DecimalNumber,
        Alphanumeric,
        Password
    }

    /// <summary>
    /// UI InputField element — a text input box with cursor, selection, and placeholder text.
    /// Captures keyboard input when focused (clicked) and renders the text contents.
    /// </summary>
    [ComponentCategory("UI")]
    [Require(typeof(RectTransform))]
    public sealed class UIInputField : UIElement
    {
        static readonly List<UIInputField> s_instances = new();

        public UIInputField()
        {
            Focusable = true;
        }

        /// <summary>Current text content.</summary>
        [Persist, HideInInspector] public string Text
        {
            get => _text;
            set
            {
                if (_text != value)
                {
                    _text = value ?? "";
                    _cursorPos = Math.Min(_cursorPos, _text.Length);
                    try { OnValueChanged?.Invoke(_text); }
                    catch (Exception ex) { Log.Error(ex, "UIInputField.OnValueChanged"); }
                }
            }
        }
        private string _text = "";

        /// <summary>Placeholder text shown when the field is empty.</summary>
        [Persist, HideInInspector] public string Placeholder { get; set; } = "Enter text...";

        /// <summary>Maximum number of characters (0 = unlimited).</summary>
        [Persist, HideInInspector] public int CharacterLimit { get; set; } = 0;

        /// <summary>Content type for input validation.</summary>
        [Persist, HideInInspector] public InputFieldContentType ContentType { get; set; } = InputFieldContentType.Standard;

        /// <summary>Font size in canvas pixels.</summary>
        [Persist, HideInInspector] public float FontSize { get; set; } = 20f;

        /// <summary>Path to the BMFont .fnt file.</summary>
        [Persist, HideInInspector] public string FontPath { get; set; } = "";

        /// <summary>Whether this field is read-only.</summary>
        [Persist, HideInInspector] public bool ReadOnly { get; set; } = false;

        // ── Colors ──
        [Persist, HideInInspector] public Color BackgroundColor { get; set; } = Color.FromRgb(0x30, 0x30, 0x30);
        [Persist, HideInInspector] public Color TextColor { get; set; } = Colors.White;
        [Persist, HideInInspector] public Color PlaceholderColor { get; set; } = Color.FromRgb(0x80, 0x80, 0x80);
        [Persist, HideInInspector] public Color CursorColor { get; set; } = Colors.White;
        [Persist, HideInInspector] public Color SelectionColor { get; set; } = Color.FromArgb(0x60, 0x40, 0xA0, 0xFF);
        /// <summary>Border drawn when focused (alpha 0 disables).</summary>
        [Persist, HideInInspector] public Color FocusedBorderColor { get; set; } = Color.FromArgb(0xFF, 0x40, 0xA0, 0xFF);
        /// <summary>Thickness in canvas pixels for the focus border.</summary>
        [Persist, HideInInspector] public float FocusBorderWidth { get; set; } = 2f;
        /// <summary>When true, clicking outside the field clears focus.</summary>
        [Persist, HideInInspector] public bool DeselectOnClickOutside { get; set; } = true;

        // ── Events ──
        /// <summary>Fired when the text changes.</summary>
        public event Action<string>? OnValueChanged;
        /// <summary>Fired when the user presses Enter/Return.</summary>
        public event Action<string>? OnEndEdit;

        // ── State ──
        private bool _isFocused;
        private int _cursorPos;
        private float _cursorBlinkTimer;
        private bool _cursorVisible = true;

        /// <summary>Whether this input field currently has focus.</summary>
        public bool IsFocused => _isFocused;

        /// <summary>True if any enabled input field is capturing keyboard .</summary>
        public static bool AnyFocused
        {
            get
            {
                for (int i = 0; i < s_instances.Count; i++)
                {
                    var f = s_instances[i];
                    if (f._isFocused && f.IsActiveAndEnabled) return true;
                }
                return false;
            }
        }

        public override void OnEnable()
        {
            base.OnEnable();
            if (!s_instances.Contains(this))
                s_instances.Add(this);
        }

        public override void OnDisable()
        {
            s_instances.Remove(this);
            base.OnDisable();
        }

        /// <summary>Called by <see cref="Game_Engine.Core.Rendering.UI.UIEventSystem"/> before pointer-down routing.</summary>
        internal static void ApplyDeselectOnPointerDown(UIElement? hitUnderPointer)
        {
            for (int i = 0; i < s_instances.Count; i++)
            {
                var f = s_instances[i];
                if (!f._isFocused || !f.DeselectOnClickOutside) continue;
                if (!ReferenceEquals(hitUnderPointer, f))
                    f._isFocused = false;
            }
        }

        // ── Pointer events ──

        public override void OnPointerDown()
        {
            if (ReadOnly) return;
            Focus();
        }

        public override void OnPointerClick()
        {
            if (ReadOnly) return;
            Focus();
        }

        /// <summary>Capture keyboard until Escape, Enter, or a click outside.</summary>
        public void Focus()
        {
            if (ReadOnly) return;
            for (int i = 0; i < s_instances.Count; i++)
            {
                var other = s_instances[i];
                if (!ReferenceEquals(other, this))
                    other._isFocused = false;
            }
            _isFocused = true;
            _cursorBlinkTimer = 0f;
            _cursorVisible = true;
            _cursorPos = _text.Length;
        }

        // ── Keyboard input (called from Update when focused) ──

        public override void Update()
        {
            if (!_isFocused) return;

            // Keep gameplay/world actions from treating typed keys as movement / binds.
            Input.Input.WorldInputEnabled = false;

            // Cursor blink
            _cursorBlinkTimer += Core.Time.deltaTime;
            if (_cursorBlinkTimer >= 0.5f)
            {
                _cursorVisible = !_cursorVisible;
                _cursorBlinkTimer = 0f;
            }

            // Handle special keys
            if (Input.Input.GetKeyDown(Input.KeyCode.Escape))
            {
                _isFocused = false;
                return;
            }

            if (Input.Input.GetKeyDown(Input.KeyCode.Enter))
            {
                _isFocused = false;
                try { OnEndEdit?.Invoke(_text); }
                catch (Exception ex) { Log.Error(ex, "UIInputField.OnEndEdit"); }
                return;
            }

            // Editor hotkeys often swallow GetKeyDown. Chars queued from the window tunnel win.
            bool fromQueue = false;
            while (Input.Input.ConsumeFieldBackspace())
            {
                fromQueue = true;
                if (_cursorPos > 0 && _text.Length > 0)
                {
                    Text = _text.Remove(_cursorPos - 1, 1);
                    _cursorPos--;
                }
            }
            while (Input.Input.ConsumeFieldDelete())
            {
                fromQueue = true;
                if (_cursorPos < _text.Length)
                    Text = _text.Remove(_cursorPos, 1);
            }
            while (Input.Input.TryDequeueFieldChar(out char queued))
            {
                fromQueue = true;
                TryInsertChar(queued);
            }
            if (fromQueue)
                return;

            if (Input.Input.GetKeyDown(Input.KeyCode.Backspace))
            {
                if (_cursorPos > 0 && _text.Length > 0)
                {
                    Text = _text.Remove(_cursorPos - 1, 1);
                    _cursorPos--;
                }
                return;
            }

            if (Input.Input.GetKeyDown(Input.KeyCode.Delete))
            {
                if (_cursorPos < _text.Length)
                {
                    Text = _text.Remove(_cursorPos, 1);
                }
                return;
            }

            if (Input.Input.GetKeyDown(Input.KeyCode.LeftArrow))
            {
                _cursorPos = Math.Max(0, _cursorPos - 1);
                ResetBlink();
                return;
            }

            if (Input.Input.GetKeyDown(Input.KeyCode.RightArrow))
            {
                _cursorPos = Math.Min(_text.Length, _cursorPos + 1);
                ResetBlink();
                return;
            }

            if (Input.Input.GetKeyDown(Input.KeyCode.Home))
            {
                _cursorPos = 0;
                ResetBlink();
                return;
            }

            if (Input.Input.GetKeyDown(Input.KeyCode.End))
            {
                _cursorPos = _text.Length;
                ResetBlink();
                return;
            }

            // Text input: check for printable character keys
            ProcessTypedCharacters();
        }

        private void ProcessTypedCharacters()
        {
            // Check common printable keys
            for (int i = (int)Input.KeyCode.A; i <= (int)Input.KeyCode.Z; i++)
            {
                if (Input.Input.GetKeyDown((Input.KeyCode)i))
                {
                    bool shift = Input.Input.GetKey(Input.KeyCode.LeftShift) || Input.Input.GetKey(Input.KeyCode.RightShift);
                    char ch = (char)(shift ? 'A' + (i - (int)Input.KeyCode.A) : 'a' + (i - (int)Input.KeyCode.A));
                    TryInsertChar(ch);
                }
            }

            for (int i = (int)Input.KeyCode.D0; i <= (int)Input.KeyCode.D9; i++)
            {
                if (Input.Input.GetKeyDown((Input.KeyCode)i))
                {
                    char ch = (char)('0' + (i - (int)Input.KeyCode.D0));
                    TryInsertChar(ch);
                }
            }

            for (int i = (int)Input.KeyCode.NumPad0; i <= (int)Input.KeyCode.NumPad9; i++)
            {
                if (Input.Input.GetKeyDown((Input.KeyCode)i))
                {
                    char ch = (char)('0' + (i - (int)Input.KeyCode.NumPad0));
                    TryInsertChar(ch);
                }
            }

            if (Input.Input.GetKeyDown(Input.KeyCode.Space)) TryInsertChar(' ');
            if (Input.Input.GetKeyDown(Input.KeyCode.OemPeriod)) TryInsertChar('.');
            if (Input.Input.GetKeyDown(Input.KeyCode.OemComma)) TryInsertChar(',');
            if (Input.Input.GetKeyDown(Input.KeyCode.OemMinus)) TryInsertChar('-');
        }

        private void TryInsertChar(char ch)
        {
            if (CharacterLimit > 0 && _text.Length >= CharacterLimit) return;

            // Content type validation
            switch (ContentType)
            {
                case InputFieldContentType.IntegerNumber:
                    if (!char.IsDigit(ch) && ch != '-') return;
                    if (ch == '-' && _cursorPos != 0) return;
                    break;
                case InputFieldContentType.DecimalNumber:
                    if (!char.IsDigit(ch) && ch != '.' && ch != '-') return;
                    if (ch == '.' && _text.Contains('.')) return;
                    if (ch == '-' && _cursorPos != 0) return;
                    break;
                case InputFieldContentType.Alphanumeric:
                    if (!char.IsLetterOrDigit(ch)) return;
                    break;
            }

            Text = _text.Insert(_cursorPos, ch.ToString());
            _cursorPos++;
            ResetBlink();
        }

        private void ResetBlink()
        {
            _cursorBlinkTimer = 0f;
            _cursorVisible = true;
        }

        public override UIDrawData GetDrawData(in RectTransform.Rect rect)
        {
            string shown = string.IsNullOrEmpty(_text) ? Placeholder : _text;
            bool placeholder = string.IsNullOrEmpty(_text);
            int need = 16 + (shown?.Length ?? 0);
            if (_quadBuffer.Length < need) _quadBuffer = new UIQuad[need];

            int qi = 0;

            // Background
            float bgA = BackgroundColor.A / 255f * Opacity;
            _quadBuffer[qi++] = new UIQuad
            {
                X0 = rect.X, Y0 = rect.Y,
                X1 = rect.X + rect.Width, Y1 = rect.Y + rect.Height,
                U0 = 0, V0 = 0, U1 = 1, V1 = 1,
                R = BackgroundColor.R / 255f, G = BackgroundColor.G / 255f, B = BackgroundColor.B / 255f, A = bgA,
                TextureHandle = 0, IsSDF = false
            };

            if (_isFocused && FocusedBorderColor.A > 0)
            {
                float w = Math.Clamp(FocusBorderWidth, 0.5f, 32f);
                float br = FocusedBorderColor.R / 255f, bgc = FocusedBorderColor.G / 255f, bb = FocusedBorderColor.B / 255f;
                float ba = FocusedBorderColor.A / 255f * Opacity;
                void PushQuad(float x0, float y0, float x1, float y1)
                {
                    _quadBuffer[qi++] = new UIQuad
                    {
                        X0 = x0, Y0 = y0, X1 = x1, Y1 = y1,
                        U0 = 0, V0 = 0, U1 = 1, V1 = 1,
                        R = br, G = bgc, B = bb, A = ba,
                        TextureHandle = 0, IsSDF = false
                    };
                }

                // Top, bottom, left, right strips (inside rect edge)
                PushQuad(rect.X, rect.Y + rect.Height - w, rect.X + rect.Width, rect.Y + rect.Height);
                PushQuad(rect.X, rect.Y, rect.X + rect.Width, rect.Y + w);
                PushQuad(rect.X, rect.Y, rect.X + w, rect.Y + rect.Height);
                PushQuad(rect.X + rect.Width - w, rect.Y, rect.X + rect.Width, rect.Y + rect.Height);
            }

            var font = UIText.ResolveFont(FontPath);
            float pad = 14f;
            float left = rect.X + pad;
            float right = rect.X + rect.Width - pad;
            if (font != null && !string.IsNullOrEmpty(shown))
            {
                float lineH = FontSize;
                float bottom = rect.Y + Math.Max(0f, (rect.Height - lineH) * 0.5f);
                var ink = placeholder ? PlaceholderColor : TextColor;
                qi = UIText.WriteLine(_quadBuffer, qi, font, shown, FontSize, left, bottom, right,
                    ink.R / 255f, ink.G / 255f, ink.B / 255f, (ink.A / 255f) * Opacity);
            }

            if (_isFocused && _cursorVisible)
            {
                float cursorW = 2f;
                float padding = pad;
                float typed = font != null ? UIText.MeasureLine(font, _text.Substring(0, Math.Clamp(_cursorPos, 0, _text.Length)), FontSize) : _cursorPos * FontSize * 0.55f;
                float cx = left + typed;
                cx = Math.Min(cx, rect.X + rect.Width - padding);

                float curA = CursorColor.A / 255f * Opacity;
                _quadBuffer[qi++] = new UIQuad
                {
                    X0 = cx, Y0 = rect.Y + 2f,
                    X1 = cx + cursorW, Y1 = rect.Y + rect.Height - 2f,
                    U0 = 0, V0 = 0, U1 = 1, V1 = 1,
                    R = CursorColor.R / 255f, G = CursorColor.G / 255f, B = CursorColor.B / 255f, A = curA,
                    TextureHandle = 0, IsSDF = false
                };
            }

            return new UIDrawData { QuadCount = qi, Quads = _quadBuffer };
        }
    }
}
