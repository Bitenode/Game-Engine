#nullable enable
using System;

namespace Game_Engine.Core.Component.UI
{
    /// <summary>
    /// Drives the sibling <see cref="UIText.Text"/> from a localization key. Updates when enabled, when
    /// <see cref="Key"/> changes and whenever <see cref="Localization.CurrentLanguage"/> changes.
    /// A key missing from every table leaves the text unchanged (or shows <see cref="Fallback"/> when set).
    /// </summary>
    [ComponentCategory("UI")]
    [Require(typeof(UIText))]
    public sealed class LocalizedText : Behavior
    {
        string _key = "";
        bool _subscribed;

        /// <summary>String table key, e.g. <c>menu.play</c>.</summary>
        [Persist]
        public string Key
        {
            get => _key;
            set
            {
                var v = value ?? "";
                if (_key == v) return;
                _key = v;
                Raise(nameof(Key));
                if (gameObject != null) Apply();
            }
        }

        /// <summary>Optional text shown when no table has <see cref="Key"/>.</summary>
        [Persist] public string Fallback { get; set; } = "";

        /// <summary>Text last written to the UIText (empty until a key resolves).</summary>
        public string ResolvedText { get; private set; } = "";

        public override void OnEnable()
        {
            Subscribe();
            Apply();
        }

        public override void Start() => Apply();

        public override void OnDisable() => Unsubscribe();

        public override void OnDestroy() => Unsubscribe();

        /// <summary>Look the key up and write it to the sibling UIText.</summary>
        public void Apply()
        {
            if (string.IsNullOrWhiteSpace(_key)) return;
            var text = GetComponent<UIText>();
            if (text == null) return;

            string value;
            if (Localization.TryGet(_key.Trim(), out var found)) value = found;
            else if (!string.IsNullOrEmpty(Fallback)) value = Fallback;
            else return;

            ResolvedText = value;
            if (!string.Equals(text.Text, value, StringComparison.Ordinal))
                text.Text = value;
        }

        void Subscribe()
        {
            if (_subscribed) return;
            Localization.LanguageChanged += OnLanguageChanged;
            _subscribed = true;
        }

        void Unsubscribe()
        {
            if (!_subscribed) return;
            Localization.LanguageChanged -= OnLanguageChanged;
            _subscribed = false;
        }

        void OnLanguageChanged(string _)
        {
            if (gameObject == null) { Unsubscribe(); return; }
            Apply();
        }
    }
}
