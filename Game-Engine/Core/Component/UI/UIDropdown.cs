#nullable enable
using System;
using Avalonia.Media;
using Game_Engine.Core.Events;

namespace Game_Engine.Core.Component.UI
{
    /// <summary>
    /// Simple dropdown: shows the selected option; click or Submit cycles, Up/Down change the index.
    /// Options are a comma-separated persist string.
    /// </summary>
    [ComponentCategory("UI")]
    [Require(typeof(RectTransform), typeof(UIImage))]
    public sealed class UIDropdown : UIElement
    {
        [Persist] public string OptionsCsv { get; set; } = "Option A,Option B,Option C";
        [Persist] public int SelectedIndex { get; set; }
        [Persist] public bool Interactable { get; set; } = true;

        public event Action<int>? OnSelectionChanged;

        /// <summary>Inspector-wired listeners; Dynamic listeners receive the new index.</summary>
        [Persist] public EngineEvent<int> OnSelectionChangedEvent
        {
            get => _onSelectionChangedEvent;
            set => _onSelectionChangedEvent = value ?? new EngineEvent<int>();
        }
        private EngineEvent<int> _onSelectionChangedEvent = new();

        public override void OnEnable()
        {
            base.OnEnable();
            Focusable = true;
            Raycastable = true;
            ClampIndex();
        }

        public string[] GetOptions()
        {
            if (string.IsNullOrWhiteSpace(OptionsCsv)) return Array.Empty<string>();
            var parts = OptionsCsv.Split(',');
            for (int i = 0; i < parts.Length; i++)
                parts[i] = parts[i].Trim();
            return parts;
        }

        public string SelectedLabel
        {
            get
            {
                var opts = GetOptions();
                if (opts.Length == 0) return "";
                ClampIndex();
                return opts[SelectedIndex];
            }
        }

        public void SetIndex(int index)
        {
            var opts = GetOptions();
            if (opts.Length == 0) { SelectedIndex = 0; return; }
            int n = ((index % opts.Length) + opts.Length) % opts.Length;
            if (n == SelectedIndex) return;
            SelectedIndex = n;
            try { OnSelectionChanged?.Invoke(SelectedIndex); }
            catch (Exception ex) { Log.Error(ex, "UIDropdown.OnSelectionChanged"); }
            _onSelectionChangedEvent.Owner = gameObject;
            _onSelectionChangedEvent.Invoke(SelectedIndex);
        }

        public void Cycle(int delta) => SetIndex(SelectedIndex + delta);

        public override void OnPointerClick()
        {
            if (!Interactable) return;
            Cycle(1);
        }

        public override void Update()
        {
            var img = GetComponent<UIImage>();
            if (img == null) return;
            img.Color = Interactable
                ? (IsPointerOver ? Color.FromRgb(0xE0, 0xE0, 0xE0) : Colors.White)
                : Color.FromRgb(0x80, 0x80, 0x80);
        }

        public override UIDrawData GetDrawData(in RectTransform.Rect rect) => UIDrawData.Empty;

        void ClampIndex()
        {
            var opts = GetOptions();
            if (opts.Length == 0) { SelectedIndex = 0; return; }
            if (SelectedIndex < 0) SelectedIndex = 0;
            if (SelectedIndex >= opts.Length) SelectedIndex = opts.Length - 1;
        }
    }
}
