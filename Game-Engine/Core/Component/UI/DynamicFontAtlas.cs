#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
#if !XBOX_UWP
using SkiaSharp;
#endif

namespace Game_Engine.Core.Component.UI
{
    /// <summary>
    /// Glyph atlas for the generated default font that can grow at runtime. Text asks for missing
    /// characters with <see cref="Request"/>; <see cref="FlushAllPending"/> (called once per UI render)
    /// draws them all in one batch, grows the atlas height when it is full, and bumps
    /// <see cref="Revision"/> so the canvas renderer re-uploads the texture.
    /// </summary>
    public sealed class DynamicFontAtlas
    {
        public const int AtlasWidth = 2048;
        public const int MaxAtlasHeight = 8192;
        const int Padding = 2;

        static readonly ConditionalWeakTable<Texture2D, DynamicFontAtlas> s_byTexture = new();
        static readonly List<WeakReference<DynamicFontAtlas>> s_live = new();
        static readonly object s_registryLock = new();
        static readonly object s_ioLock = new();

        readonly object _sync = new();
        readonly HashSet<int> _pending = new();
        readonly HashSet<int> _failed = new();
        int _cursorX = Padding, _cursorY = Padding;
        int _savedRevision = -1;

        public BitmapFont Font { get; }
        public string FamilyName { get; }
        public float SizePx { get; }
        public int Width { get; private set; }
        public int Height { get; private set; }

        /// <summary>Incremented whenever pixels or glyph UVs change.</summary>
        public int Revision { get; private set; }

        /// <summary>Where <see cref="AddGlyphs"/> saves the updated .fnt/.png (null = memory only).</summary>
        public string? FntPath { get; set; }

        /// <summary>Current atlas texture (replaced when the atlas grows).</summary>
        public Texture2D? Texture => Font.AtlasTexture;

        DynamicFontAtlas(BitmapFont font, string family, float sizePx)
        {
            Font = font;
            FamilyName = family;
            SizePx = sizePx;
        }

        /// <summary>False on platforms without SkiaSharp (Xbox), where atlases are baked at build time.</summary>
        public static bool IsSupported
        {
            get
            {
#if XBOX_UWP
                return false;
#else
                return true;
#endif
            }
        }

        public static bool TryGet(Texture2D? tex, out DynamicFontAtlas atlas)
        {
            if (tex != null && s_byTexture.TryGetValue(tex, out var a)) { atlas = a; return true; }
            atlas = null!;
            return false;
        }

        /// <summary>Every atlas still in use.</summary>
        public static List<DynamicFontAtlas> LiveAtlases()
        {
            var list = new List<DynamicFontAtlas>();
            lock (s_registryLock)
            {
                for (int i = s_live.Count - 1; i >= 0; i--)
                {
                    if (s_live[i].TryGetTarget(out var a)) list.Add(a);
                    else s_live.RemoveAt(i);
                }
            }
            return list;
        }

        void Register(Texture2D tex)
        {
            s_byTexture.AddOrUpdate(tex, this);
        }

        /// <summary>Bake a new atlas containing <paramref name="codepoints"/>.</summary>
        public static DynamicFontAtlas? Create(string family, float sizePx, IEnumerable<int> codepoints)
        {
#if XBOX_UWP
            return null;
#else
            var font = new BitmapFont { Name = family, Size = sizePx, ScaleW = AtlasWidth };
            using (var probe = CreateSkFont(family, sizePx, out var typeface))
            {
                var m = probe.Metrics;
                font.LineHeight = MathF.Ceiling(-m.Ascent + m.Descent + m.Leading);
                font.Base = MathF.Ceiling(-m.Ascent);
                typeface.Dispose();
            }
            int height = 1024;
            font.ScaleH = height;
            var tex = new Texture2D(AtlasWidth, height, new byte[AtlasWidth * height * 4]);
            font.AtlasTexture = tex;

            var atlas = new DynamicFontAtlas(font, family, sizePx) { Width = AtlasWidth, Height = height };
            font.Dynamic = atlas;
            atlas.Register(tex);
            lock (s_registryLock) s_live.Add(new WeakReference<DynamicFontAtlas>(atlas));
            atlas.AddGlyphsCore(codepoints, save: false);
            return atlas;
#endif
        }

        /// <summary>Make a loaded generated font extensible. Returns null when unsupported.</summary>
        public static DynamicFontAtlas? Attach(BitmapFont font, string? fntPath)
        {
#if XBOX_UWP
            return null;
#else
            var tex = font.AtlasTexture;
            if (tex == null || tex.Rgba == null || tex.Rgba.Length < tex.Width * tex.Height * 4) return null;
            if (TryGet(tex, out var existing)) return existing;
            if (Math.Abs(font.ScaleW - tex.Width) > 0.5f || Math.Abs(font.ScaleH - tex.Height) > 0.5f) return null;

            string family = string.IsNullOrWhiteSpace(font.Name) ? DefaultFontGenerator.FontFamilyName : font.Name;
            float size = font.Size > 0 ? font.Size : DefaultFontGenerator.FontSizePx;
            var atlas = new DynamicFontAtlas(font, family, size) { Width = tex.Width, Height = tex.Height, FntPath = fntPath };
            atlas.RecomputeCursor();
            font.Dynamic = atlas;
            atlas.Register(tex);
            lock (s_registryLock) s_live.Add(new WeakReference<DynamicFontAtlas>(atlas));
            return atlas;
#endif
        }

        void RecomputeCursor()
        {
            int maxY = -1, maxRight = Padding;
            foreach (var g in Font.Glyphs.Values)
            {
                int y = (int)g.Y;
                int right = (int)MathF.Ceiling(g.X + g.Width);
                if (y > maxY) { maxY = y; maxRight = right; }
                else if (y == maxY && right > maxRight) maxRight = right;
            }
            if (maxY < 0) { _cursorX = Padding; _cursorY = Padding; return; }
            _cursorX = maxRight + Padding;
            _cursorY = maxY;
        }

        /// <summary>Queue a character for the next <see cref="FlushAllPending"/>.</summary>
        public void Request(int codepoint)
        {
            if (!IsSupported || !IsDrawable(codepoint)) return;
            lock (_sync)
            {
                if (Font.Glyphs.ContainsKey(codepoint) || _failed.Contains(codepoint)) return;
                if (_pending.Add(codepoint))
                {
                    lock (s_registryLock) s_hasPending = true;
                }
            }
        }

        static bool s_hasPending;

        /// <summary>True while some atlas has queued characters.</summary>
        public static bool HasPending { get { lock (s_registryLock) return s_hasPending; } }

        /// <summary>Bake every queued character on every atlas. Cheap when nothing is queued.</summary>
        public static int FlushAllPending()
        {
            lock (s_registryLock)
            {
                if (!s_hasPending) return 0;
                s_hasPending = false;
            }
            int added = 0;
            foreach (var atlas in LiveAtlases())
            {
                int[] cps;
                lock (atlas._sync)
                {
                    if (atlas._pending.Count == 0) continue;
                    cps = new int[atlas._pending.Count];
                    atlas._pending.CopyTo(cps);
                    atlas._pending.Clear();
                }
                added += atlas.AddGlyphs(cps);
            }
            return added;
        }

        /// <summary>Bake <paramref name="codepoints"/> now. Returns how many glyphs were added.</summary>
        public int AddGlyphs(IEnumerable<int> codepoints) => AddGlyphsCore(codepoints, save: true);

        static bool IsDrawable(int cp)
            => cp >= 0x20 && cp <= 0x10FFFF && !(cp >= 0x7F && cp < 0xA0) && !(cp >= 0xD800 && cp <= 0xDFFF);

        int AddGlyphsCore(IEnumerable<int> codepoints, bool save)
        {
#if XBOX_UWP
            return 0;
#else
            int added;
            lock (_sync)
            {
                var todo = new List<int>();
                var unique = new HashSet<int>();
                foreach (var cp in codepoints)
                {
                    if (!IsDrawable(cp) || Font.Glyphs.ContainsKey(cp) || _failed.Contains(cp) || !unique.Add(cp)) continue;
                    todo.Add(cp);
                }
                if (todo.Count == 0) return 0;
                todo.Sort();
                added = Bake(todo);
                if (added > 0) Revision++;
            }
            if (added > 0 && save && !string.IsNullOrEmpty(FntPath) && PersistDynamicGlyphs)
                Save(FntPath!, async: true);
            return added;
#endif
        }

        /// <summary>Write dynamically added glyphs back to the .fnt/.png (editor only by default).</summary>
        public static bool PersistDynamicGlyphs { get; set; } =
#if PLAYER
            false;
#else
            true;
#endif

#if !XBOX_UWP
        SKTypeface? _typeface;
        SKFont? _skFont;
        readonly Dictionary<string, SKFont> _fallbacks = new(StringComparer.Ordinal);

        static SKFont CreateSkFont(string family, float sizePx, out SKTypeface typeface)
        {
            typeface = SKTypeface.FromFamilyName(family, SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)
                       ?? SKTypeface.Default;
            return new SKFont(typeface, sizePx);
        }

        SKFont? FontFor(int cp)
        {
            _skFont ??= CreateSkFont(FamilyName, SizePx, out _typeface);
            if (_typeface != null && _typeface.ContainsGlyph(cp)) return _skFont;
            try
            {
                var fallback = SKFontManager.Default.MatchCharacter(FamilyName, SKFontStyle.Normal, null, cp);
                if (fallback == null) return null;
                string key = fallback.FamilyName ?? "";
                if (_fallbacks.TryGetValue(key, out var f)) { fallback.Dispose(); return f; }
                f = new SKFont(fallback, SizePx);
                _fallbacks[key] = f;
                return f;
            }
            catch
            {
                return null;
            }
        }

        readonly struct Placement
        {
            public readonly int Codepoint, X, Y, W;
            public readonly float Advance, Left;
            public readonly SKFont SkFont;
            public readonly string Text;
            public Placement(int cp, int x, int y, int w, float advance, float left, SKFont font, string text)
            { Codepoint = cp; X = x; Y = y; W = w; Advance = advance; Left = left; SkFont = font; Text = text; }
        }

        int Bake(List<int> todo)
        {
            int cellH = (int)MathF.Ceiling(Math.Max(1f, Font.LineHeight));
            float baseline = Font.Base > 0 ? Font.Base : cellH * 0.8f;
            var placements = new List<Placement>(todo.Count);
            int cx = _cursorX, cy = _cursorY;

            foreach (var cp in todo)
            {
                var f = FontFor(cp);
                if (f == null) { _failed.Add(cp); continue; }
                string s = char.ConvertFromUtf32(cp);
                float advance = f.MeasureText(s);
                f.MeasureText(s, out SKRect bounds);
                int w = Math.Max(2, (int)MathF.Ceiling(bounds.Width) + 2);
                if (cx + w + Padding > Width)
                {
                    cx = Padding;
                    cy += cellH + Padding;
                }
                if (cy + cellH + Padding > MaxAtlasHeight) { _failed.Add(cp); continue; }
                placements.Add(new Placement(cp, cx, cy, w, advance, bounds.Left, f, s));
                cx += w + Padding;
            }
            if (placements.Count == 0) return 0;

            int need = cy + cellH + Padding;
            if (need > Height)
            {
                int h = Height;
                while (h < need) h *= 2;
                Grow(Math.Min(h, MaxAtlasHeight));
            }

            var tex = Font.AtlasTexture!;
            var handle = GCHandle.Alloc(tex.Rgba, GCHandleType.Pinned);
            try
            {
                using var bmp = new SKBitmap();
                bmp.InstallPixels(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Unpremul),
                    handle.AddrOfPinnedObject(), Width * 4);
                using var canvas = new SKCanvas(bmp);
                using var paint = new SKPaint { IsAntialias = true, Color = SKColors.White };
                foreach (var p in placements)
                {
                    canvas.Save();
                    canvas.ClipRect(new SKRect(p.X, p.Y, p.X + p.W, p.Y + cellH));
                    canvas.DrawText(p.Text, p.X - p.Left, p.Y + baseline, SKTextAlign.Left, p.SkFont, paint);
                    canvas.Restore();
                }
                canvas.Flush();
            }
            finally
            {
                handle.Free();
            }

            foreach (var p in placements)
            {
                var g = new BitmapGlyph
                {
                    Id = p.Codepoint,
                    X = p.X,
                    Y = p.Y,
                    Width = p.W,
                    Height = cellH,
                    OffsetX = p.Left,
                    OffsetY = 0f,
                    Advance = p.Advance
                };
                SetUv(g);
                Font.Glyphs[p.Codepoint] = g;
            }
            _cursorX = cx;
            _cursorY = cy;
            return placements.Count;
        }
#endif

        void SetUv(BitmapGlyph g)
        {
            g.U0 = g.X / Width;
            g.V0 = g.Y / Height;
            g.U1 = (g.X + g.Width) / Width;
            g.V1 = (g.Y + g.Height) / Height;
        }

        void Grow(int newHeight)
        {
            if (newHeight <= Height) return;
            var old = Font.AtlasTexture!;
            var rgba = new byte[Width * newHeight * 4];
            Buffer.BlockCopy(old.Rgba, 0, rgba, 0, Math.Min(old.Rgba.Length, rgba.Length));
            var tex = new Texture2D(Width, newHeight, rgba);
            Height = newHeight;
            Font.ScaleH = newHeight;
            Font.AtlasTexture = tex;
            Register(tex);
            foreach (var g in Font.Glyphs.Values) SetUv(g);
        }

        /// <summary>BMFont text for the current glyph set.</summary>
        public string BuildFntText(string pngFileName)
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.Append(inv, $"info face=\"{FamilyName}\" size={SizePx:0.##} bold=0 italic=0 charset=\"{DefaultFontGenerator.GeneratedTag}\" unicode=1 stretchH=100 smooth=1 aa=1 padding=0,0,0,0 spacing=1,1 outline=0\n");
            sb.Append(inv, $"common lineHeight={Font.LineHeight:0.##} base={Font.Base:0.##} scaleW={Width} scaleH={Height} pages=1 packed=0 alphaChnl=0 redChnl=4 greenChnl=4 blueChnl=4\n");
            sb.Append(inv, $"page id=0 file=\"{pngFileName}\"\n");
            var ids = new List<int>(Font.Glyphs.Keys);
            ids.Sort();
            sb.Append(inv, $"chars count={ids.Count}\n");
            foreach (var id in ids)
            {
                var g = Font.Glyphs[id];
                sb.Append(inv, $"char id={id} x={g.X:0} y={g.Y:0} width={g.Width:0} height={g.Height:0} xoffset={g.OffsetX:0.0##} yoffset={g.OffsetY:0.0##} xadvance={g.Advance:0.0##} page=0 chnl=15\n");
            }
            return sb.ToString();
        }

        /// <summary>Write the .fnt and its .png. <paramref name="async"/> encodes on a worker thread from a pixel snapshot.</summary>
        public void Save(string fntPath, bool async)
        {
#if XBOX_UWP
            return;
#else
            string dir = Path.GetDirectoryName(fntPath) ?? ".";
            string pngName = Path.GetFileNameWithoutExtension(fntPath) + ".png";
            string pngPath = Path.Combine(dir, pngName);
            byte[] pixels;
            string fnt;
            int w, h, rev;
            lock (_sync)
            {
                pixels = (byte[])Font.AtlasTexture!.Rgba.Clone();
                fnt = BuildFntText(pngName);
                w = Width; h = Height; rev = Revision;
            }

            void Write()
            {
                lock (s_ioLock)
                {
                    if (rev < _savedRevision) return;
                    try
                    {
                        Directory.CreateDirectory(dir);
                        using (var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul)))
                        {
                            Marshal.Copy(pixels, 0, bmp.GetPixels(), Math.Min(pixels.Length, w * h * 4));
                            using var image = SKImage.FromBitmap(bmp);
                            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                            using var stream = File.Create(pngPath);
                            data.SaveTo(stream);
                        }
                        File.WriteAllText(fntPath, fnt);
                        _savedRevision = rev;
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[DynamicFontAtlas] Could not save '{fntPath}': {ex.Message}");
                    }
                }
            }

            if (async) Task.Run(Write);
            else Write();
#endif
        }
    }
}
