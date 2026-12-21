#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Avalonia.Media;
using Game_Engine.Core.Events;
using Game_Engine.Core.Input;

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
    /// UI InputField element — a single-line text box with caret, selection (Shift+arrows, mouse drag,
    /// double-click word, Ctrl+A), clipboard (Ctrl+C/X/V) and placeholder text.
    /// Captures keyboard input when focused (clicked) and renders the text contents.
    /// </summary>
    [ComponentCategory("UI")]
    [Require(typeof(RectTransform))]
    public sealed class UIInputField : UIElement
    {
        static readonly List<UIInputField> s_instances = new();

        const float TextPadding = 14f;
        const long DoubleClickMs = 350;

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
                value ??= "";
                if (_text == value) return;
                _text = value;
                _caret = Math.Min(_caret, _text.Length);
                _anchor = Math.Min(_anchor, _text.Length);
                try { OnValueChanged?.Invoke(_text); }
                catch (Exception ex) { Log.Error(ex, "UIInputField.OnValueChanged"); }
                if (_started)
                {
                    _onValueChangedEvent.Owner = gameObject;
                    _onValueChangedEvent.Invoke(_text);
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
        /// <summary>Highlight drawn behind selected text.</summary>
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

        /// <summary>Inspector-wired listeners called when the text changes (after Start). Dynamic listeners receive the text.</summary>
        [Persist] public EngineEvent<string> OnValueChangedEvent
        {
            get => _onValueChangedEvent;
            set => _onValueChangedEvent = value ?? new EngineEvent<string>();
        }
        private EngineEvent<string> _onValueChangedEvent = new();

        /// <summary>Inspector-wired listeners called when the user presses Enter. Dynamic listeners receive the text.</summary>
        [Persist] public EngineEvent<string> OnEndEditEvent
        {
            get => _onEndEditEvent;
            set => _onEndEditEvent = value ?? new EngineEvent<string>();
        }
        private EngineEvent<string> _onEndEditEvent = new();

        // ── State ──
        private bool _isFocused;
        private bool _started;
        private int _caret;
        private int _anchor;
        private float _cursorBlinkTimer;
        private bool _cursorVisible = true;
        private float _scrollX;
        private float _textOriginX;
        private bool _dragging;
        private long _lastClickTick = long.MinValue / 2;
        private int _lastClickIndex = -1;
        private string? _pendingPaste;
        private readonly List<KeyCode> _keysDown = new(8);
        private float[] _offsets = new float[32];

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

        // ── Caret / selection API ──

        /// <summary>Caret index (0..Text.Length). Setting it clears the selection.</summary>
        public int CaretPosition
        {
            get => _caret;
            set { _caret = _anchor = Math.Clamp(value, 0, _text.Length); ResetBlink(); }
        }

        /// <summary>Fixed end of the selection; the caret is the moving end.</summary>
        public int SelectionAnchor => _anchor;

        public int SelectionStart => Math.Min(_caret, _anchor);
        public int SelectionEnd => Math.Max(_caret, _anchor);
        public bool HasSelection => _caret != _anchor;
        public string SelectedText => HasSelection ? _text.Substring(SelectionStart, SelectionEnd - SelectionStart) : "";

        /// <summary>Select from <paramref name="anchor"/> to <paramref name="caret"/> (caret ends up at <paramref name="caret"/>).</summary>
        public void Select(int anchor, int caret)
        {
            _anchor = Math.Clamp(anchor, 0, _text.Length);
            _caret = Math.Clamp(caret, 0, _text.Length);
            ResetBlink();
        }

        public void SelectAll() => Select(0, _text.Length);

        /// <summary>Move the caret; with <paramref name="extendSelection"/> the anchor stays put.</summary>
        public void MoveCaret(int position, bool extendSelection)
        {
            _caret = Math.Clamp(position, 0, _text.Length);
            if (!extendSelection) _anchor = _caret;
            ResetBlink();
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
            _dragging = false;
            base.OnDisable();
        }

        public override void Start()
        {
            base.Start();
            _started = true;
        }

        /// <summary>Called by <see cref="Game_Engine.Core.Rendering.UI.UIEventSystem"/> before pointer-down routing.</summary>
        internal static void ApplyDeselectOnPointerDown(UIElement? hitUnderPointer)
        {
            for (int i = 0; i < s_instances.Count; i++)
            {
                var f = s_instances[i];
                if (!f._isFocused || !f.DeselectOnClickOutside) continue;
                if (!ReferenceEquals(hitUnderPointer, f))
                {
                    f._isFocused = false;
                    f._dragging = false;
                }
            }
        }

        // ── Pointer events ──

        public override void OnPointerDown()
        {
            if (ReadOnly) return;
            bool wasFocused = _isFocused;
            Focus();
            if (!TryGetPointerCanvasX(out float px)) return;

            int idx = GetCharacterIndexAt(px);
            long now = Environment.TickCount64;
            bool shift = Input.Input.GetKey(KeyCode.LeftShift) || Input.Input.GetKey(KeyCode.RightShift);
            if (wasFocused && now - _lastClickTick <= DoubleClickMs && idx == _lastClickIndex)
            {
                SelectWordAt(idx);
                _dragging = false;
                _lastClickTick = long.MinValue / 2;
            }
            else
            {
                MoveCaret(idx, shift && wasFocused);
                _dragging = true;
                _lastClickTick = now;
            }
            _lastClickIndex = idx;
        }

        public override void OnPointerUp()
        {
            _dragging = false;
        }

        public override void OnPointerClick()
        {
            if (ReadOnly) return;
            Focus();
        }

        /// <summary>Capture keyboard until Escape, Enter, or a click outside. Keeps the caret if already focused.</summary>
        public void Focus()
        {
            if (ReadOnly) return;
            for (int i = 0; i < s_instances.Count; i++)
            {
                var other = s_instances[i];
                if (!ReferenceEquals(other, this))
                {
                    other._isFocused = false;
                    other._dragging = false;
                }
            }
            if (!_isFocused)
            {
                _isFocused = true;
                _caret = _anchor = _text.Length;
            }
            ResetBlink();
        }

        /// <summary>Release keyboard focus.</summary>
        public void Blur()
        {
            _isFocused = false;
            _dragging = false;
        }

        // ── Keyboard input (called from Update when focused) ──

        public override void Update()
        {
            if (!_isFocused) { _dragging = false; return; }

            // Keep gameplay/world actions from treating typed keys as movement / binds.
            Input.Input.WorldInputEnabled = false;

            // Cursor blink
            _cursorBlinkTimer += Core.Time.deltaTime;
            if (_cursorBlinkTimer >= 0.5f)
            {
                _cursorVisible = !_cursorVisible;
                _cursorBlinkTimer = 0f;
            }

            ApplyPendingPaste();

            // Handle special keys
            if (Input.Input.GetKeyDown(KeyCode.Escape))
            {
                Blur();
                return;
            }

            if (Input.Input.GetKeyDown(KeyCode.Enter))
            {
                Blur();
                try { OnEndEdit?.Invoke(_text); }
                catch (Exception ex) { Log.Error(ex, "UIInputField.OnEndEdit"); }
                _onEndEditEvent.Owner = gameObject;
                _onEndEditEvent.Invoke(_text);
                return;
            }

            if (_dragging)
            {
                if (Input.Input.GetMouse(MouseButton.Left) && TryGetPointerCanvasX(out float px))
                    MoveCaret(GetCharacterIndexAt(px), extendSelection: true);
                else if (!Input.Input.GetMouse(MouseButton.Left))
                    _dragging = false;
            }

            // Editor hotkeys often swallow GetKeyDown. Edits queued from the window tunnel win.
            bool fromQueue = false;
            while (Input.Input.TryDequeueFieldEdit(out var edit))
            {
                fromQueue = true;
                ApplyEdit(edit);
                if (!_isFocused) return;
            }
            if (fromQueue)
                return;

            // Hosts that only feed key state (the standalone player) land here.
            bool shift = Input.Input.GetKey(KeyCode.LeftShift) || Input.Input.GetKey(KeyCode.RightShift);
            bool ctrl = Input.Input.GetKey(KeyCode.LeftCtrl) || Input.Input.GetKey(KeyCode.RightCtrl);
            Input.Input.GetKeysDownThisFrame(_keysDown);
            foreach (var key in _keysDown)
            {
                if (Input.Input.TryMapFieldEdit(key, shift, ctrl, out var edit))
                    ApplyEdit(edit);
            }
        }

        /// <summary>Apply one editing key (typing, navigation, clipboard).</summary>
        public void ApplyEdit(in FieldEdit edit)
        {
            switch (edit.Kind)
            {
                case FieldEditKind.Char:
                    InsertText(edit.Char.ToString());
                    break;
                case FieldEditKind.Backspace:
                    if (!DeleteSelection() && _caret > 0)
                    {
                        int from = edit.Ctrl ? PreviousWordBoundary(_caret) : PreviousCharIndex(_caret);
                        RemoveRange(from, _caret);
                    }
                    break;
                case FieldEditKind.Delete:
                    if (!DeleteSelection() && _caret < _text.Length)
                    {
                        int to = edit.Ctrl ? NextWordBoundary(_caret) : NextCharIndex(_caret);
                        RemoveRange(_caret, to);
                    }
                    break;
                case FieldEditKind.Left:
                    if (HasSelection && !edit.Shift && !edit.Ctrl) MoveCaret(SelectionStart, false);
                    else MoveCaret(edit.Ctrl ? PreviousWordBoundary(_caret) : PreviousCharIndex(_caret), edit.Shift);
                    break;
                case FieldEditKind.Right:
                    if (HasSelection && !edit.Shift && !edit.Ctrl) MoveCaret(SelectionEnd, false);
                    else MoveCaret(edit.Ctrl ? NextWordBoundary(_caret) : NextCharIndex(_caret), edit.Shift);
                    break;
                case FieldEditKind.Home:
                    MoveCaret(0, edit.Shift);
                    break;
                case FieldEditKind.End:
                    MoveCaret(_text.Length, edit.Shift);
                    break;
                case FieldEditKind.SelectAll:
                    SelectAll();
                    break;
                case FieldEditKind.Copy:
                    Copy();
                    break;
                case FieldEditKind.Cut:
                    Cut();
                    break;
                case FieldEditKind.Paste:
                    Paste();
                    break;
            }
        }

        // ── Editing ──

        /// <summary>
        /// Insert text at the caret, replacing the selection. Characters the content type rejects and anything past
        /// <see cref="CharacterLimit"/> are dropped; line breaks become nothing (single-line field).
        /// </summary>
        public void InsertText(string? text)
        {
            if (ReadOnly || text == null) return;
            int start = SelectionStart, end = SelectionEnd;
            string before = _text.Substring(0, start);
            string after = _text.Substring(end);
            int room = CharacterLimit > 0 ? Math.Max(0, CharacterLimit - before.Length - after.Length) : int.MaxValue;

            var sb = new StringBuilder(Math.Min(text.Length, 256));
            foreach (char raw in text)
            {
                if (sb.Length >= room) break;
                char ch = raw == '\t' ? ' ' : raw;
                if (ch == '\r' || ch == '\n') continue;
                if (char.IsControl(ch)) continue;
                if (!Accepts(ch, before, sb, after)) continue;
                sb.Append(ch);
            }
            if (sb.Length > 0 && char.IsHighSurrogate(sb[^1])) sb.Length--;
            if (sb.Length == 0 && start == end) return;

            _caret = _anchor = start + sb.Length;
            Text = before + sb + after;
            _caret = _anchor = Math.Min(start + sb.Length, _text.Length);
            ResetBlink();
        }

        bool Accepts(char ch, string before, StringBuilder inserted, string after)
        {
            int pos = before.Length + inserted.Length;
            switch (ContentType)
            {
                case InputFieldContentType.IntegerNumber:
                    if (char.IsDigit(ch)) return true;
                    return ch == '-' && pos == 0 && after.IndexOf('-') < 0;
                case InputFieldContentType.DecimalNumber:
                    if (char.IsDigit(ch)) return true;
                    if (ch == '-') return pos == 0 && after.IndexOf('-') < 0;
                    if (ch == '.')
                        return before.IndexOf('.') < 0 && after.IndexOf('.') < 0 && inserted.ToString().IndexOf('.') < 0;
                    return false;
                case InputFieldContentType.Alphanumeric:
                    return char.IsLetterOrDigit(ch);
                default:
                    return true;
            }
        }

        /// <summary>Remove the selected text. False when nothing was selected.</summary>
        public bool DeleteSelection()
        {
            if (!HasSelection) return false;
            RemoveRange(SelectionStart, SelectionEnd);
            return true;
        }

        void RemoveRange(int from, int to)
        {
            from = Math.Clamp(from, 0, _text.Length);
            to = Math.Clamp(to, from, _text.Length);
            if (to <= from) return;
            _caret = _anchor = from;
            Text = _text.Remove(from, to - from);
            _caret = _anchor = Math.Min(from, _text.Length);
            ResetBlink();
        }

        /// <summary>Copy the selection to the clipboard (disabled for passwords).</summary>
        public void Copy()
        {
            if (!HasSelection || ContentType == InputFieldContentType.Password) return;
            ClipboardBridge.SetText(SelectedText);
        }

        /// <summary>Copy then delete the selection (disabled for passwords).</summary>
        public void Cut()
        {
            if (!HasSelection || ReadOnly || ContentType == InputFieldContentType.Password) return;
            ClipboardBridge.SetText(SelectedText);
            DeleteSelection();
        }

        /// <summary>Insert clipboard text at the caret. Applied immediately when the clipboard answers synchronously, else on a later Update.</summary>
        public void Paste()
        {
            if (ReadOnly) return;
            bool now = ClipboardBridge.GetText(t => Interlocked.Exchange(ref _pendingPaste, t ?? ""));
            if (now) ApplyPendingPaste();
        }

        void ApplyPendingPaste()
        {
            var text = Interlocked.Exchange(ref _pendingPaste, null);
            if (!string.IsNullOrEmpty(text) && (_isFocused || !_started)) InsertText(text);
        }

        // ── Word / char navigation ──

        static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

        int PreviousCharIndex(int pos)
        {
            if (pos <= 0) return 0;
            pos--;
            if (pos > 0 && char.IsLowSurrogate(_text[pos]) && char.IsHighSurrogate(_text[pos - 1])) pos--;
            return pos;
        }

        int NextCharIndex(int pos)
        {
            if (pos >= _text.Length) return _text.Length;
            pos++;
            if (pos < _text.Length && char.IsLowSurrogate(_text[pos]) && char.IsHighSurrogate(_text[pos - 1])) pos++;
            return pos;
        }

        int PreviousWordBoundary(int pos)
        {
            if (ContentType == InputFieldContentType.Password) return 0;
            int i = Math.Clamp(pos, 0, _text.Length);
            while (i > 0 && !IsWordChar(_text[i - 1])) i--;
            while (i > 0 && IsWordChar(_text[i - 1])) i--;
            return i;
        }

        int NextWordBoundary(int pos)
        {
            if (ContentType == InputFieldContentType.Password) return _text.Length;
            int i = Math.Clamp(pos, 0, _text.Length);
            while (i < _text.Length && IsWordChar(_text[i])) i++;
            while (i < _text.Length && !IsWordChar(_text[i])) i++;
            return i;
        }

        /// <summary>Select the word touching <paramref name="index"/> (double-click).</summary>
        public void SelectWordAt(int index)
        {
            index = Math.Clamp(index, 0, _text.Length);
            if (ContentType == InputFieldContentType.Password) { SelectAll(); return; }
            int s = index, e = index;
            bool onWord = (index < _text.Length && IsWordChar(_text[index])) || (index > 0 && IsWordChar(_text[index - 1]));
            if (onWord)
            {
                while (s > 0 && IsWordChar(_text[s - 1])) s--;
                while (e < _text.Length && IsWordChar(_text[e])) e++;
            }
            else
            {
                while (s > 0 && !IsWordChar(_text[s - 1])) s--;
                while (e < _text.Length && !IsWordChar(_text[e])) e++;
            }
            Select(s, e);
        }

        private void ResetBlink()
        {
            _cursorBlinkTimer = 0f;
            _cursorVisible = true;
        }

        // ── Layout helpers ──

        string DisplayText(BitmapFont? font)
        {
            if (ContentType != InputFieldContentType.Password || _text.Length == 0) return _text;
            char mask = font != null && font.Glyphs.ContainsKey(0x2022) ? '\u2022' : '*';
            return new string(mask, _text.Length);
        }

        /// <summary>Fills <see cref="_offsets"/> with the x offset of every caret index (length + 1 entries).</summary>
        void ComputeOffsets(BitmapFont? font, string display)
        {
            if (_offsets.Length < display.Length + 1) _offsets = new float[Math.Max(display.Length + 1, _offsets.Length * 2)];
            float x = 0f;
            float scale = font != null ? FontSize / Math.Max(1f, font.LineHeight) : 0f;
            _offsets[0] = 0f;
            for (int i = 0; i < display.Length; i++)
            {
                char c = display[i];
                bool pair = char.IsHighSurrogate(c) && i + 1 < display.Length && char.IsLowSurrogate(display[i + 1]);
                int cp = pair ? char.ConvertToUtf32(c, display[i + 1]) : c;
                float before = x;
                if (font != null && font.TryGetGlyphOrFallback(cp, out var g)) x += g.Advance * scale;
                else x += FontSize * 0.45f;
                if (pair)
                {
                    // A caret inside a surrogate pair sits before it.
                    _offsets[i + 1] = before;
                    _offsets[i + 2] = x;
                    i++;
                }
                else
                {
                    _offsets[i + 1] = x;
                }
            }
        }

        /// <summary>Caret index closest to canvas-space <paramref name="canvasX"/>, using the last drawn layout.</summary>
        public int GetCharacterIndexAt(float canvasX)
        {
            var font = UIText.ResolveFont(FontPath);
            string display = DisplayText(font);
            ComputeOffsets(font, display);
            float local = canvasX - _textOriginX;
            if (local <= 0f) return 0;
            for (int i = 0; i < display.Length; i++)
            {
                float mid = (_offsets[i] + _offsets[i + 1]) * 0.5f;
                if (local < mid) return i;
            }
            return display.Length;
        }

        bool TryGetPointerCanvasX(out float x)
        {
            x = 0f;
            var canvas = GetCanvas();
            if (canvas == null || !canvas.IsScreenSpace) return false;
            var vp = Input.Input.ViewportSize;
            float vpW = vp.X > 0 ? vp.X : canvas.ReferenceResolutionX;
            float vpH = vp.Y > 0 ? vp.Y : canvas.ReferenceResolutionY;
            float scale = canvas.GetScaleFactor(vpW, vpH);
            if (scale <= 0f) return false;
            x = Input.Input.MousePosition.X / scale;
            return true;
        }

        // ── Drawing ──

        public override UIDrawData GetDrawData(in RectTransform.Rect rect)
        {
            var font = UIText.ResolveFont(FontPath);
            bool placeholder = string.IsNullOrEmpty(_text);
            string shown = placeholder ? (Placeholder ?? "") : DisplayText(font);
            int need = 12 + shown.Length * 1;
            if (_quadBuffer.Length < need) _quadBuffer = new UIQuad[need];

            int qi = 0;

            // Background
            float bgA = BackgroundColor.A / 255f * Opacity;
            _quadBuffer[qi++] = SolidQuad(rect.X, rect.Y, rect.X + rect.Width, rect.Y + rect.Height, BackgroundColor, bgA);

            if (_isFocused && FocusedBorderColor.A > 0)
            {
                float w = Math.Clamp(FocusBorderWidth, 0.5f, 32f);
                float ba = FocusedBorderColor.A / 255f * Opacity;
                // Top, bottom, left, right strips (inside rect edge)
                _quadBuffer[qi++] = SolidQuad(rect.X, rect.Y + rect.Height - w, rect.X + rect.Width, rect.Y + rect.Height, FocusedBorderColor, ba);
                _quadBuffer[qi++] = SolidQuad(rect.X, rect.Y, rect.X + rect.Width, rect.Y + w, FocusedBorderColor, ba);
                _quadBuffer[qi++] = SolidQuad(rect.X, rect.Y, rect.X + w, rect.Y + rect.Height, FocusedBorderColor, ba);
                _quadBuffer[qi++] = SolidQuad(rect.X + rect.Width - w, rect.Y, rect.X + rect.Width, rect.Y + rect.Height, FocusedBorderColor, ba);
            }

            float left = rect.X + TextPadding;
            float right = Math.Max(left, rect.X + rect.Width - TextPadding);
            float viewW = right - left;
            float lineH = FontSize;
            float bottom = rect.Y + Math.Max(0f, (rect.Height - lineH) * 0.5f);

            // Keep the caret in view by scrolling the text horizontally.
            ComputeOffsets(font, placeholder ? "" : shown);
            int caret = Math.Clamp(_caret, 0, _text.Length);
            if (_isFocused && !placeholder)
            {
                float total = _offsets[shown.Length];
                float caretOff = _offsets[caret];
                if (caretOff - _scrollX > viewW) _scrollX = caretOff - viewW;
                if (caretOff - _scrollX < 0f) _scrollX = caretOff;
                _scrollX = Math.Clamp(_scrollX, 0f, Math.Max(0f, total - viewW));
            }
            else
            {
                _scrollX = 0f;
            }
            _textOriginX = left - _scrollX;

            if (_isFocused && !placeholder && HasSelection && SelectionColor.A > 0)
            {
                float x0 = Math.Max(left, _textOriginX + _offsets[SelectionStart]);
                float x1 = Math.Min(right, _textOriginX + _offsets[SelectionEnd]);
                if (x1 > x0)
                {
                    float y0 = Math.Max(rect.Y + 1f, bottom - 2f);
                    float y1 = Math.Min(rect.Y + rect.Height - 1f, bottom + lineH + 2f);
                    _quadBuffer[qi++] = SolidQuad(x0, y0, x1, y1, SelectionColor, SelectionColor.A / 255f * Opacity);
                }
            }

            if (font != null && shown.Length > 0)
            {
                var ink = placeholder ? PlaceholderColor : TextColor;
                qi = WriteClippedLine(qi, font, shown, _textOriginX, bottom, left, right,
                    ink.R / 255f, ink.G / 255f, ink.B / 255f, (ink.A / 255f) * Opacity);
            }

            if (_isFocused && _cursorVisible)
            {
                float cursorW = 2f;
                float cx = placeholder ? left : _textOriginX + _offsets[caret];
                cx = Math.Clamp(cx, left - 1f, right);
                if (qi >= _quadBuffer.Length) Array.Resize(ref _quadBuffer, qi + 4);
                _quadBuffer[qi++] = SolidQuad(cx, rect.Y + 2f, cx + cursorW, rect.Y + rect.Height - 2f, CursorColor, CursorColor.A / 255f * Opacity);
            }

            return new UIDrawData { QuadCount = qi, Quads = _quadBuffer };
        }

        static UIQuad SolidQuad(float x0, float y0, float x1, float y1, Color c, float a) => new()
        {
            X0 = x0, Y0 = y0, X1 = x1, Y1 = y1,
            U0 = 0, V0 = 0, U1 = 1, V1 = 1,
            R = c.R / 255f, G = c.G / 255f, B = c.B / 255f, A = a,
            TextureHandle = 0, IsSDF = false
        };

        /// <summary>Glyph quads starting at <paramref name="originX"/>, cut to [<paramref name="clipLeft"/>, <paramref name="clipRight"/>].</summary>
        int WriteClippedLine(int qi, BitmapFont font, string text, float originX, float bottom, float clipLeft, float clipRight,
            float r, float g, float b, float a)
        {
            float scale = FontSize / Math.Max(1f, font.LineHeight);
            float x = originX;
            for (int i = 0; i < text.Length; i++)
            {
                int cp = UIText.NextCodepoint(text, ref i);
                if (!font.TryGetGlyphOrFallback(cp, out var glyph))
                {
                    x += FontSize * 0.45f;
                    continue;
                }
                float adv = glyph.Advance * scale;
                if (cp == ' ') { x += adv; continue; }
                float gx0 = x + glyph.OffsetX * scale;
                float gx1 = gx0 + glyph.Width * scale;
                x += adv;
                if (gx1 <= clipLeft) continue;
                if (gx0 >= clipRight) break;

                float u0 = glyph.U0, u1 = glyph.U1;
                float span = glyph.U1 - glyph.U0;
                float w = gx1 - gx0;
                float cx0 = Math.Max(gx0, clipLeft), cx1 = Math.Min(gx1, clipRight);
                if (w > 0f)
                {
                    u0 = glyph.U0 + span * ((cx0 - gx0) / w);
                    u1 = glyph.U0 + span * ((cx1 - gx0) / w);
                }
                gx0 = cx0;
                gx1 = cx1;

                float gy = bottom + (font.LineHeight - glyph.OffsetY - glyph.Height) * scale;
                if (qi >= _quadBuffer.Length) Array.Resize(ref _quadBuffer, _quadBuffer.Length * 2 + 4);
                _quadBuffer[qi++] = new UIQuad
                {
                    X0 = gx0, Y0 = gy,
                    X1 = gx1, Y1 = gy + glyph.Height * scale,
                    U0 = u0, V0 = glyph.V1,
                    U1 = u1, V1 = glyph.V0,
                    R = r, G = g, B = b, A = a,
                    Texture = font.AtlasTexture,
                    TextureHandle = 0,
                    IsSDF = font.IsSDF
                };
            }
            return qi;
        }
    }
}
