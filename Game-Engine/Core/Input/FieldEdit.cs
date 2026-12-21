namespace Game_Engine.Core.Input
{
    /// <summary>What a queued text-field key does.</summary>
    public enum FieldEditKind
    {
        Char,
        Backspace,
        Delete,
        Left,
        Right,
        Home,
        End,
        SelectAll,
        Copy,
        Cut,
        Paste
    }

    /// <summary>One key press routed to the focused <c>UIInputField</c> (see <see cref="Input.PushFieldEdit(KeyCode, bool)"/>).</summary>
    public readonly struct FieldEdit
    {
        public FieldEditKind Kind { get; }
        /// <summary>Typed character for <see cref="FieldEditKind.Char"/>.</summary>
        public char Char { get; }
        /// <summary>Shift held: navigation extends the selection.</summary>
        public bool Shift { get; }
        /// <summary>Ctrl held: navigation and deletion move by words.</summary>
        public bool Ctrl { get; }

        public FieldEdit(FieldEditKind kind, char ch = '\0', bool shift = false, bool ctrl = false)
        {
            Kind = kind;
            Char = ch;
            Shift = shift;
            Ctrl = ctrl;
        }

        public static FieldEdit Type(char ch) => new(FieldEditKind.Char, ch);

        public override string ToString() => Kind == FieldEditKind.Char ? $"Char '{Char}'" : $"{Kind}{(Shift ? "+Shift" : "")}{(Ctrl ? "+Ctrl" : "")}";
    }
}
