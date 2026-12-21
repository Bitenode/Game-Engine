#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using Avalonia.Media;

namespace Game_Engine.Core.Component.UI
{
    /// <summary>Text horizontal alignment.</summary>
    public enum TextAnchor { Left, Center, Right }

    /// <summary>
    /// UI Text element — renders text inside a RectTransform using a bitmap font atlas.
    /// Supports font size scaling, alignment, word wrap and rich-text tags
    /// (<c>&lt;b&gt;</c>, <c>&lt;i&gt;</c>, <c>&lt;color=…&gt;</c>, <c>&lt;size=…&gt;</c>).
    /// </summary>
    [ComponentCategory("UI")]
    [Require(typeof(RectTransform))]
    public sealed class UIText : UIElement
    {
        /// <summary>The text string to display.</summary>
        [Persist] public string Text { get; set; } = "Text";

        /// <summary>Font size in canvas pixels.</summary>
        [Persist] public float FontSize { get; set; } = 24f;

        /// <summary>Path to the BMFont .fnt file (project-relative or absolute).</summary>
        [Persist] public string FontPath { get; set; } = "";

        /// <summary>Horizontal text alignment within the rect.</summary>
        [Persist] public TextAnchor Alignment { get; set; } = TextAnchor.Left;

        /// <summary>Wrap text to fit the rect width.</summary>
        [Persist] public bool WordWrap { get; set; } = true;

        /// <summary>Line spacing multiplier (1.0 = default).</summary>
        [Persist] public float LineSpacing { get; set; } = 1.0f;

        /// <summary>Interpret &lt;b&gt;, &lt;i&gt;, &lt;color=…&gt; and &lt;size=…&gt; tags. Unknown tags are drawn as typed.</summary>
        [Persist] public bool RichText { get; set; } = true;

        /// <summary>Horizontal offset applied to italic glyphs per pixel of height above the baseline.</summary>
        public const float ItalicShear = 0.21f;

        // ── Font caching ──
        private static readonly Dictionary<string, BitmapFont> s_fontCache = new(StringComparer.OrdinalIgnoreCase);
        private static string? s_cachedDefaultFontRoot;
        private static BitmapFont? s_cachedDefaultFont;
        private static string? s_failedDefaultFontRoot;
        private static long s_failedDefaultFontTick;

        /// <summary>
        /// Load or return the cached BitmapFont for the current FontPath.
        /// Falls back to a built-in default font if the path is empty.
        /// </summary>
        private BitmapFont? GetFont() => ResolveFont(FontPath);

        /// <summary>Shared bitmap font lookup for text and input fields.</summary>
        public static BitmapFont? ResolveFont(string fontPath)
        {
            if (string.IsNullOrEmpty(fontPath))
            {
                var proj = ProjectService.Current;
                if (proj == null) return null;

                if (s_cachedDefaultFont != null
                    && string.Equals(s_cachedDefaultFontRoot, proj.RootPath, StringComparison.OrdinalIgnoreCase))
                    return s_cachedDefaultFont;

                if (string.Equals(s_failedDefaultFontRoot, proj.RootPath, StringComparison.OrdinalIgnoreCase)
                    && Environment.TickCount64 - s_failedDefaultFontTick < 5000)
                    return null;

                var dir = DefaultFontGenerator.DefaultFontDirectory(proj);
                var font = dir != null ? DefaultFontGenerator.LoadDefaultFont(dir) : null;
                if (font == null)
                {
                    s_failedDefaultFontRoot = proj.RootPath;
                    s_failedDefaultFontTick = Environment.TickCount64;
                    return null;
                }
                s_cachedDefaultFontRoot = proj.RootPath;
                s_cachedDefaultFont = font;
                return font;
            }

            if (s_fontCache.TryGetValue(fontPath, out var cached))
                return cached;

            try
            {
                string absPath = fontPath;
                if (!Path.IsPathRooted(absPath))
                {
                    var proj = ProjectService.Current;
                    if (proj != null)
                        absPath = Path.GetFullPath(Path.Combine(proj.RootPath, absPath));
                }

                if (File.Exists(absPath))
                {
                    var loaded = DefaultFontGenerator.IsGeneratedFont(absPath)
                        ? DefaultFontGenerator.LoadGeneratedFont(absPath)
                        : BitmapFont.Load(absPath);
                    if (loaded != null)
                    {
                        s_fontCache[fontPath] = loaded;
                        return loaded;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[UIText] Failed to load font '{fontPath}': {ex.Message}");
            }

            return null;
        }

        /// <summary>Drop cached fonts so the next draw reloads them from disk.</summary>
        public static void ClearFontCache()
        {
            s_fontCache.Clear();
            s_cachedDefaultFont = null;
            s_cachedDefaultFontRoot = null;
            s_failedDefaultFontRoot = null;
            DefaultFontGenerator.ResetCache();
        }

        /// <summary>Write one line of plain glyphs. Returns the new quad index. Stops at <paramref name="right"/>.</summary>
        public static int WriteLine(UIQuad[] buffer, int index, BitmapFont font, string text, float fontSize,
            float left, float bottom, float right, float r, float g, float b, float a)
        {
            if (string.IsNullOrEmpty(text) || index >= buffer.Length) return index;
            float scale = fontSize / Math.Max(1f, font.LineHeight);
            float x = left;
            for (int i = 0; i < text.Length; i++)
            {
                int cp = NextCodepoint(text, ref i);
                if (!font.TryGetGlyphOrFallback(cp, out var glyph))
                {
                    x += fontSize * 0.45f;
                    continue;
                }
                float gw = glyph.Width * scale;
                float gh = glyph.Height * scale;
                float gx = x + glyph.OffsetX * scale;
                if (gx > right) break;
                float gy = bottom + (font.LineHeight - glyph.OffsetY - glyph.Height) * scale;
                if (index >= buffer.Length) break;
                if (cp != ' ')
                {
                    buffer[index++] = new UIQuad
                    {
                        X0 = gx, Y0 = gy,
                        X1 = gx + gw, Y1 = gy + gh,
                        U0 = glyph.U0, V0 = glyph.V1,
                        U1 = glyph.U1, V1 = glyph.V0,
                        R = r, G = g, B = b, A = a,
                        Texture = font.AtlasTexture,
                        TextureHandle = 0,
                        IsSDF = font.IsSDF
                    };
                }
                x += glyph.Advance * scale;
            }
            return index;
        }

        /// <summary>Width of plain (tag-free) single-line text.</summary>
        public static float MeasureLine(BitmapFont font, string text, float fontSize)
        {
            if (string.IsNullOrEmpty(text)) return 0f;
            float scale = fontSize / Math.Max(1f, font.LineHeight);
            float w = 0f;
            for (int i = 0; i < text.Length; i++)
            {
                int cp = NextCodepoint(text, ref i);
                if (!font.TryGetGlyphOrFallback(cp, out var glyph))
                {
                    w += fontSize * 0.45f;
                    continue;
                }
                w += glyph.Advance * scale;
            }
            return w;
        }

        /// <summary>Codepoint at <paramref name="i"/>; advances <paramref name="i"/> past a surrogate pair.</summary>
        internal static int NextCodepoint(string s, ref int i)
        {
            char c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                int cp = char.ConvertToUtf32(c, s[i + 1]);
                i++;
                return cp;
            }
            return c;
        }

        // ── Layout ──

        struct StyledChar
        {
            public int Codepoint;
            public float Size;
            public bool Bold, Italic;
            public Color? Color;
        }

        struct LineInfo
        {
            public int Start, End;     // [Start, End) into the char list
            public float Width;        // without trailing spaces
            public float MaxSize;
        }

        sealed class Layout
        {
            public readonly List<StyledChar> Chars = new(64);
            public readonly List<LineInfo> Lines = new(8);
            public float Width, Height;
        }

        static float BoldOffset(float size) => Math.Max(1f, size / 32f);

        static float Advance(BitmapFont font, in StyledChar c)
        {
            float k = c.Size / Math.Max(1f, font.LineHeight);
            if (c.Codepoint == '\t')
            {
                float sp = font.TryGetGlyphOrFallback(' ', out var spg) ? spg.Advance * k : c.Size * 0.3f;
                return sp * 4f;
            }
            float adv = font.TryGetGlyphOrFallback(c.Codepoint, out var g) ? g.Advance * k : c.Size * 0.45f;
            if (c.Bold && c.Codepoint != ' ') adv += BoldOffset(c.Size);
            return adv;
        }

        static void BuildChars(List<StyledChar> chars, string text, float fontSize, bool rich)
        {
            chars.Clear();
            if (string.IsNullOrEmpty(text)) return;
            if (rich && text.IndexOf('<') >= 0)
            {
                foreach (var run in RichTextParser.Parse(text, fontSize))
                    AppendChars(chars, run.Text, run.Size ?? fontSize, run.Bold, run.Italic, run.Color);
            }
            else
            {
                AppendChars(chars, text, fontSize, false, false, null);
            }
        }

        static void AppendChars(List<StyledChar> chars, string s, float size, bool bold, bool italic, Color? color)
        {
            for (int i = 0; i < s.Length; i++)
            {
                int cp = NextCodepoint(s, ref i);
                if (cp == '\r') continue;
                chars.Add(new StyledChar { Codepoint = cp, Size = size, Bold = bold, Italic = italic, Color = color });
            }
        }

        static void LayoutChars(Layout layout, BitmapFont font, float maxWidth, bool wrap, float lineSpacing, float fontSize)
        {
            var chars = layout.Chars;
            var lines = layout.Lines;
            lines.Clear();
            bool doWrap = wrap && maxWidth > 0f;

            int lineStart = 0;
            int lastSpace = -1;
            float x = 0f;
            for (int i = 0; i <= chars.Count; i++)
            {
                if (i == chars.Count || chars[i].Codepoint == '\n')
                {
                    AddLine(layout, font, lineStart, i, fontSize);
                    lineStart = i + 1;
                    lastSpace = -1;
                    x = 0f;
                    continue;
                }
                var c = chars[i];
                float w = Advance(font, c);
                if (doWrap && c.Codepoint != ' ' && i > lineStart && x + w > maxWidth)
                {
                    if (lastSpace > lineStart)
                    {
                        AddLine(layout, font, lineStart, lastSpace, fontSize);
                        lineStart = lastSpace + 1;
                    }
                    else
                    {
                        AddLine(layout, font, lineStart, i, fontSize);
                        lineStart = i;
                    }
                    lastSpace = -1;
                    x = 0f;
                    for (int j = lineStart; j < i; j++) x += Advance(font, chars[j]);
                }
                if (c.Codepoint == ' ') lastSpace = i;
                x += w;
            }

            float width = 0f, height = 0f;
            foreach (var l in lines)
            {
                width = Math.Max(width, l.Width);
                height += l.MaxSize * lineSpacing;
            }
            layout.Width = width;
            layout.Height = height;
        }

        static void AddLine(Layout layout, BitmapFont font, int start, int end, float fontSize)
        {
            var chars = layout.Chars;
            float maxSize = 0f;
            int trimEnd = end;
            while (trimEnd > start && chars[trimEnd - 1].Codepoint == ' ') trimEnd--;
            float w = 0f;
            for (int i = start; i < end; i++)
            {
                if (chars[i].Size > maxSize) maxSize = chars[i].Size;
                if (i < trimEnd) w += Advance(font, chars[i]);
            }
            if (maxSize <= 0f)
                maxSize = start < chars.Count ? chars[start].Size : (chars.Count > 0 ? chars[^1].Size : fontSize);
            layout.Lines.Add(new LineInfo { Start = start, End = end, Width = w, MaxSize = maxSize });
        }

        readonly Layout _layout = new();
        string? _parsedText;
        float _parsedSize;
        bool _parsedRich;

        void EnsureChars()
        {
            if (_parsedText == Text && _parsedSize == FontSize && _parsedRich == RichText) return;
            BuildChars(_layout.Chars, Text, FontSize, RichText);
            _parsedText = Text;
            _parsedSize = FontSize;
            _parsedRich = RichText;
        }

        /// <summary>Size the text needs (after tags and wrapping). <paramref name="maxWidth"/> ≤ 0 means no wrapping.</summary>
        public (float Width, float Height) GetPreferredSize(float maxWidth = 0f)
        {
            var font = GetFont();
            if (font == null) return (0f, 0f);
            EnsureChars();
            LayoutChars(_layout, font, maxWidth, WordWrap, LineSpacing, FontSize);
            return (_layout.Width, _layout.Height);
        }

        /// <summary>Measure <paramref name="text"/> as a UIText with the given settings would lay it out.</summary>
        public static (float Width, float Height) MeasureText(BitmapFont font, string text, float fontSize,
            bool richText = true, float maxWidth = 0f, float lineSpacing = 1f)
        {
            var layout = new Layout();
            BuildChars(layout.Chars, text, fontSize, richText);
            LayoutChars(layout, font, maxWidth, maxWidth > 0f, lineSpacing, fontSize);
            return (layout.Width, layout.Height);
        }

        public override UIDrawData GetDrawData(in RectTransform.Rect rect)
        {
            var (r, g, b, a) = GetFinalColor();
            if (a <= 0f || string.IsNullOrEmpty(Text)) return UIDrawData.Empty;

            var font = GetFont();
            if (font == null)
            {
                // Fallback: render a colored rect to indicate "no font"
                return base.GetDrawData(in rect);
            }

            EnsureChars();
            LayoutChars(_layout, font, rect.Width, WordWrap, LineSpacing, FontSize);
            var chars = _layout.Chars;
            var lines = _layout.Lines;
            if (lines.Count == 0) return UIDrawData.Empty;

            float lh = Math.Max(1f, font.LineHeight);
            float descent = font.LineHeight - font.Base;
            int qi = 0;
            float top = rect.Y + rect.Height;
            // Sit the block in the middle of a taller rect so button labels don't cling to the top edge.
            if (_layout.Height < rect.Height)
                top -= (rect.Height - _layout.Height) * 0.5f;

            foreach (var line in lines)
            {
                float lineH = line.MaxSize * LineSpacing;
                float bottom = top - lineH;
                top = bottom;
                if (bottom + lineH < rect.Y) break; // below visible area

                float baseline = bottom + descent * (line.MaxSize / lh);
                float x = Alignment switch
                {
                    TextAnchor.Center => rect.X + (rect.Width - line.Width) * 0.5f,
                    TextAnchor.Right => rect.X + rect.Width - line.Width,
                    _ => rect.X
                };

                for (int i = line.Start; i < line.End; i++)
                {
                    var c = chars[i];
                    float adv = Advance(font, c);
                    if (c.Codepoint == ' ' || c.Codepoint == '\t' || !font.TryGetGlyphOrFallback(c.Codepoint, out var glyph))
                    {
                        x += adv;
                        continue;
                    }

                    float k = c.Size / lh;
                    float gx = x + glyph.OffsetX * k;
                    float y1 = baseline + (font.Base - glyph.OffsetY) * k;
                    float y0 = y1 - glyph.Height * k;
                    float gw = glyph.Width * k;

                    float cr = r, cg = g, cb = b, ca = a;
                    if (c.Color is Color tc)
                    {
                        cr = tc.R / 255f; cg = tc.G / 255f; cb = tc.B / 255f;
                        ca = a * (tc.A / 255f);
                    }

                    int needed = qi + (c.Bold ? 2 : 1);
                    if (_quadBuffer.Length < needed)
                        Array.Resize(ref _quadBuffer, Math.Max(needed, Math.Max(16, _quadBuffer.Length * 2)));

                    var quad = new UIQuad
                    {
                        X0 = gx, Y0 = y0,
                        X1 = gx + gw, Y1 = y1,
                        U0 = glyph.U0, V0 = glyph.V1, // flip V for bottom-up
                        U1 = glyph.U1, V1 = glyph.V0,
                        R = cr, G = cg, B = cb, A = ca,
                        Texture = font.AtlasTexture,
                        TextureHandle = 0,
                        IsSDF = font.IsSDF,
                        SkewX = c.Italic ? ItalicShear : 0f,
                        SkewOriginY = baseline
                    };
                    _quadBuffer[qi++] = quad;
                    if (c.Bold)
                    {
                        float off = BoldOffset(c.Size);
                        quad.X0 += off;
                        quad.X1 += off;
                        _quadBuffer[qi++] = quad;
                    }
                    x += adv;
                }
            }

            return new UIDrawData { QuadCount = qi, Quads = _quadBuffer };
        }
    }

    // =====================================================================
    // BitmapFont — BMFont text-format parser + glyph data
    // =====================================================================

    /// <summary>A single glyph in a bitmap font atlas.</summary>
    public sealed class BitmapGlyph
    {
        public int Id;
        public float X, Y;           // atlas position in pixels (top-left origin)
        public float U0, V0, U1, V1; // normalised UV coordinates
        public float Width, Height;  // glyph size in pixels
        public float OffsetX, OffsetY; // bearing
        public float Advance;        // horizontal advance in pixels
    }

    /// <summary>
    /// A bitmap font loaded from BMFont text format (.fnt).
    /// Stores glyph metrics, atlas texture, and metadata.
    /// </summary>
    public sealed class BitmapFont
    {
        public string Name { get; set; } = "";
        /// <summary>Rasterised size from the .fnt info line (0 when unknown).</summary>
        public float Size { get; set; }
        public float LineHeight { get; set; } = 32f;
        public float Base { get; set; } = 26f;
        public float ScaleW { get; set; } = 256f;
        public float ScaleH { get; set; } = 256f;
        public bool IsSDF { get; set; }

        public Dictionary<int, BitmapGlyph> Glyphs { get; } = new(128);
        public Texture2D? AtlasTexture { get; set; }

        /// <summary>Growable atlas for generated fonts; null for fixed BMFont files.</summary>
        public DynamicFontAtlas? Dynamic { get; internal set; }

        /// <summary>Ask the dynamic atlas (if any) to add <paramref name="codepoint"/> on the next flush.</summary>
        public void RequestGlyph(int codepoint) => Dynamic?.Request(codepoint);

        /// <summary>
        /// Glyph for <paramref name="codepoint"/>, or the '?' glyph while a missing character is queued for
        /// the dynamic atlas. False when neither exists.
        /// </summary>
        public bool TryGetGlyphOrFallback(int codepoint, out BitmapGlyph glyph)
        {
            if (Glyphs.TryGetValue(codepoint, out var g) && g != null) { glyph = g; return true; }
            if (codepoint >= 0x20) Dynamic?.Request(codepoint);
            if (Glyphs.TryGetValue('?', out g) && g != null) { glyph = g; return true; }
            glyph = null!;
            return false;
        }

        /// <summary>
        /// Load a BMFont text-format .fnt file and its atlas texture.
        /// <paramref name="cacheAtlas"/> = false decodes a private copy of the atlas (needed when it will be modified).
        /// </summary>
        public static BitmapFont Load(string fntPath, bool cacheAtlas = true)
        {
            var font = new BitmapFont();
            string dir = Path.GetDirectoryName(fntPath) ?? "";
            string? atlasFile = null;

            foreach (string rawLine in File.ReadLines(fntPath))
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;

                if (line.StartsWith("info "))
                {
                    font.Name = ParseString(line, "face");
                    font.Size = Math.Abs(ParseFloat(line, "size"));
                }
                else if (line.StartsWith("common "))
                {
                    font.LineHeight = ParseFloat(line, "lineHeight");
                    font.Base = ParseFloat(line, "base");
                    font.ScaleW = ParseFloat(line, "scaleW");
                    font.ScaleH = ParseFloat(line, "scaleH");
                }
                else if (line.StartsWith("page "))
                {
                    atlasFile = ParseString(line, "file");
                }
                else if (line.StartsWith("char "))
                {
                    int id = (int)ParseFloat(line, "id");
                    float x = ParseFloat(line, "x");
                    float y = ParseFloat(line, "y");
                    float w = ParseFloat(line, "width");
                    float h = ParseFloat(line, "height");
                    float xoff = ParseFloat(line, "xoffset");
                    float yoff = ParseFloat(line, "yoffset");
                    float xadv = ParseFloat(line, "xadvance");

                    float sw = font.ScaleW > 0 ? font.ScaleW : 1f;
                    float sh = font.ScaleH > 0 ? font.ScaleH : 1f;

                    font.Glyphs[id] = new BitmapGlyph
                    {
                        Id = id,
                        X = x,
                        Y = y,
                        U0 = x / sw,
                        V0 = y / sh,
                        U1 = (x + w) / sw,
                        V1 = (y + h) / sh,
                        Width = w,
                        Height = h,
                        OffsetX = xoff,
                        OffsetY = yoff,
                        Advance = xadv
                    };
                }
            }

            // Load atlas texture
            if (!string.IsNullOrEmpty(atlasFile))
            {
                string atlasPath = Path.Combine(dir, atlasFile);
                if (File.Exists(atlasPath))
                {
                    try { font.AtlasTexture = cacheAtlas ? Texture2D.FromFile(atlasPath) : Texture2D.FromFileUncached(atlasPath); }
                    catch (Exception ex) { Log.Warning($"[BitmapFont] Failed to load atlas '{atlasPath}': {ex.Message}"); }
                }
            }

            // Detect SDF from filename convention
            font.IsSDF = fntPath.Contains("sdf", StringComparison.OrdinalIgnoreCase);

            return font;
        }

        private static float ParseFloat(string line, string key)
        {
            string pattern = " " + key + "=";
            int idx = line.IndexOf(pattern, StringComparison.Ordinal);
            if (idx < 0) return 0f;

            idx += pattern.Length;
            int end = idx;
            while (end < line.Length && line[end] != ' ' && line[end] != '\t')
                end++;

            if (float.TryParse(line.AsSpan(idx, end - idx),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float val))
                return val;
            return 0f;
        }

        private static string ParseString(string line, string key)
        {
            string pattern = key + "=\"";
            int idx = line.IndexOf(pattern, StringComparison.Ordinal);
            if (idx < 0)
            {
                // Try without quotes
                pattern = key + "=";
                idx = line.IndexOf(pattern, StringComparison.Ordinal);
                if (idx < 0) return "";
                idx += pattern.Length;
                int end2 = idx;
                while (end2 < line.Length && line[end2] != ' ' && line[end2] != '\t')
                    end2++;
                return line[idx..end2];
            }

            idx += pattern.Length;
            int end = line.IndexOf('"', idx);
            return end < 0 ? line[idx..] : line[idx..end];
        }
    }
}
