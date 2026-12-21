#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Avalonia.Media;

namespace Game_Engine.Core.Component.UI
{
    /// <summary>A span of text sharing one rich-text style.</summary>
    public sealed class RichTextRun
    {
        public string Text { get; init; } = "";
        public bool Bold { get; init; }
        public bool Italic { get; init; }
        /// <summary>Tag color, or null to use the element color.</summary>
        public Color? Color { get; init; }
        /// <summary>Font size in canvas pixels from a size tag, or null for the element font size.</summary>
        public float? Size { get; init; }

        internal bool SameStyle(bool bold, bool italic, Color? color, float? size)
            => Bold == bold && Italic == italic && Nullable.Equals(Color, color) && Nullable.Equals(Size, size);

        public override string ToString() => $"\"{Text}\" b={Bold} i={Italic} color={Color} size={Size}";
    }

    /// <summary>
    /// Parses simple rich-text tags: <c>&lt;b&gt;</c>, <c>&lt;i&gt;</c>, <c>&lt;color=#RRGGBB&gt;</c> /
    /// <c>#RRGGBBAA</c> / named colors, and <c>&lt;size=N&gt;</c> (pixels or <c>N%</c>). Tags nest; a
    /// closing tag ends the innermost open tag of its kind. Unknown or malformed tags, and closing tags
    /// with nothing open, stay in the text literally. Unclosed tags run to the end of the string.
    /// </summary>
    public static class RichTextParser
    {
        enum TagOp { OpenBold, CloseBold, OpenItalic, CloseItalic, OpenColor, CloseColor, OpenSize, CloseSize }

        /// <summary>Split <paramref name="text"/> into styled runs. Percentage sizes resolve against <paramref name="baseSize"/>.</summary>
        public static List<RichTextRun> Parse(string? text, float baseSize = 24f)
        {
            var runs = new List<RichTextRun>();
            if (string.IsNullOrEmpty(text)) return runs;

            var sb = new StringBuilder(text.Length);
            int bold = 0, italic = 0;
            var colors = new List<Color>(2);
            var sizes = new List<float>(2);

            void Flush()
            {
                if (sb.Length == 0) return;
                Color? c = colors.Count > 0 ? colors[^1] : null;
                float? s = sizes.Count > 0 ? sizes[^1] : null;
                if (runs.Count > 0 && runs[^1].SameStyle(bold > 0, italic > 0, c, s))
                {
                    var prev = runs[^1];
                    runs[^1] = new RichTextRun { Text = prev.Text + sb, Bold = prev.Bold, Italic = prev.Italic, Color = prev.Color, Size = prev.Size };
                }
                else
                {
                    runs.Add(new RichTextRun { Text = sb.ToString(), Bold = bold > 0, Italic = italic > 0, Color = c, Size = s });
                }
                sb.Clear();
            }

            int i = 0;
            while (i < text.Length)
            {
                char ch = text[i];
                if (ch == '<')
                {
                    int close = text.IndexOf('>', i + 1);
                    int nextOpen = text.IndexOf('<', i + 1);
                    if (close > i && (nextOpen < 0 || nextOpen > close))
                    {
                        var body = text.AsSpan(i + 1, close - i - 1);
                        float current = sizes.Count > 0 ? sizes[^1] : baseSize;
                        if (TryParseTag(body, current, out var op, out var color, out var size)
                            && IsApplicable(op, bold, italic, colors.Count, sizes.Count))
                        {
                            Flush();
                            switch (op)
                            {
                                case TagOp.OpenBold: bold++; break;
                                case TagOp.CloseBold: bold--; break;
                                case TagOp.OpenItalic: italic++; break;
                                case TagOp.CloseItalic: italic--; break;
                                case TagOp.OpenColor: colors.Add(color); break;
                                case TagOp.CloseColor: colors.RemoveAt(colors.Count - 1); break;
                                case TagOp.OpenSize: sizes.Add(size); break;
                                case TagOp.CloseSize: sizes.RemoveAt(sizes.Count - 1); break;
                            }
                            i = close + 1;
                            continue;
                        }
                    }
                }
                sb.Append(ch);
                i++;
            }
            Flush();
            return runs;
        }

        /// <summary>Text with recognised tags removed (what <see cref="Parse"/> would draw).</summary>
        public static string StripTags(string? text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('<') < 0) return text ?? "";
            var runs = Parse(text);
            var sb = new StringBuilder(text.Length);
            foreach (var r in runs) sb.Append(r.Text);
            return sb.ToString();
        }

        static bool IsApplicable(TagOp op, int bold, int italic, int colorDepth, int sizeDepth) => op switch
        {
            TagOp.CloseBold => bold > 0,
            TagOp.CloseItalic => italic > 0,
            TagOp.CloseColor => colorDepth > 0,
            TagOp.CloseSize => sizeDepth > 0,
            _ => true
        };

        static bool TryParseTag(ReadOnlySpan<char> body, float currentSize, out TagOp op, out Color color, out float size)
        {
            op = default;
            color = default;
            size = 0f;
            body = body.Trim();
            if (body.Length == 0) return false;

            if (body.Equals("b", StringComparison.OrdinalIgnoreCase)) { op = TagOp.OpenBold; return true; }
            if (body.Equals("/b", StringComparison.OrdinalIgnoreCase)) { op = TagOp.CloseBold; return true; }
            if (body.Equals("i", StringComparison.OrdinalIgnoreCase)) { op = TagOp.OpenItalic; return true; }
            if (body.Equals("/i", StringComparison.OrdinalIgnoreCase)) { op = TagOp.CloseItalic; return true; }
            if (body.Equals("/color", StringComparison.OrdinalIgnoreCase)) { op = TagOp.CloseColor; return true; }
            if (body.Equals("/size", StringComparison.OrdinalIgnoreCase)) { op = TagOp.CloseSize; return true; }

            int eq = body.IndexOf('=');
            if (eq <= 0) return false;
            var name = body[..eq].Trim();
            var value = Unquote(body[(eq + 1)..].Trim());
            if (value.Length == 0) return false;

            if (name.Equals("color", StringComparison.OrdinalIgnoreCase) || name.Equals("colour", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseColor(value, out color)) return false;
                op = TagOp.OpenColor;
                return true;
            }
            if (name.Equals("size", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseSize(value, currentSize, out size)) return false;
                op = TagOp.OpenSize;
                return true;
            }
            return false;
        }

        static ReadOnlySpan<char> Unquote(ReadOnlySpan<char> v)
        {
            if (v.Length >= 2 && (v[0] == '"' || v[0] == '\'') && v[^1] == v[0])
                return v[1..^1].Trim();
            return v;
        }

        /// <summary>Accepts <c>#RGB</c>, <c>#RGBA</c>, <c>#RRGGBB</c>, <c>#RRGGBBAA</c> (alpha last) and CSS/Avalonia color names.</summary>
        public static bool TryParseColor(ReadOnlySpan<char> value, out Color color)
        {
            color = default;
            if (value.Length == 0) return false;
            if (value[0] == '#')
            {
                var hex = value[1..];
                if (hex.Length is not (3 or 4 or 6 or 8)) return false;
                foreach (var c in hex)
                    if (!Uri.IsHexDigit(c)) return false;
                if (hex.Length is 3 or 4)
                {
                    byte r = (byte)(HexVal(hex[0]) * 17), g = (byte)(HexVal(hex[1]) * 17), b = (byte)(HexVal(hex[2]) * 17);
                    byte a = hex.Length == 4 ? (byte)(HexVal(hex[3]) * 17) : (byte)255;
                    color = Color.FromArgb(a, r, g, b);
                    return true;
                }
                byte R = byte.Parse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                byte G = byte.Parse(hex[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                byte B = byte.Parse(hex[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                byte A = hex.Length == 8 ? byte.Parse(hex[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture) : (byte)255;
                color = Color.FromArgb(A, R, G, B);
                return true;
            }
            foreach (var c in value)
                if (!char.IsLetter(c)) return false;
            return Color.TryParse(value.ToString(), out color);
        }

        static int HexVal(char c) => c <= '9' ? c - '0' : (char.ToLowerInvariant(c) - 'a' + 10);

        static bool TryParseSize(ReadOnlySpan<char> value, float currentSize, out float size)
        {
            size = 0f;
            bool percent = false;
            if (value.Length > 0 && value[^1] == '%') { percent = true; value = value[..^1]; }
            else if (value.Length > 2 && (value[^2] == 'p' || value[^2] == 'P') && (value[^1] == 'x' || value[^1] == 'X')) value = value[..^2];
            if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return false;
            if (float.IsNaN(v) || float.IsInfinity(v)) return false;
            size = percent ? currentSize * v / 100f : v;
            if (size <= 0f || size > 2048f) return false;
            return true;
        }
    }
}
