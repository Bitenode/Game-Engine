#nullable enable
using System;
using System.Collections.Generic;
using System.IO;

namespace Game_Engine.Core.Component.UI
{
    /// <summary>
    /// Generates the default bitmap font (.fnt + .png) with SkiaSharp. The baked set covers ASCII,
    /// Latin-1 Supplement, Latin Extended-A and common typographic punctuation; any other character
    /// is added to the atlas the first time text uses it (see <see cref="DynamicFontAtlas"/>).
    /// </summary>
    public static class DefaultFontGenerator
    {
        public const int FontSizePx = 96;
        public const string FontFamilyName = "Segoe UI";

        /// <summary>Written into the .fnt <c>charset</c> field so generated fonts can be recognised and upgraded.</summary>
        public const string GeneratedTag = "GE-DYN-2";

        const string Punctuation =
            "\u2013\u2014\u2018\u2019\u201A\u201C\u201D\u201E\u2020\u2021\u2022\u2026\u2030\u2039\u203A\u20AC\u2122\u0192\u02C6\u02DC\u2212\uFFFD";

        static readonly object s_lock = new();
        static readonly Dictionary<string, BitmapFont> s_loaded = new(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<int> s_extra = new();

        /// <summary>Codepoints baked into a freshly generated default font.</summary>
        public static IReadOnlyList<int> DefaultCodepoints { get; } = BuildDefaultCodepoints();

        static List<int> BuildDefaultCodepoints()
        {
            var list = new List<int>(400);
            for (int c = 32; c <= 126; c++) list.Add(c);
            for (int c = 0xA0; c <= 0x17F; c++) list.Add(c);
            foreach (char c in Punctuation) list.Add(c);
            return list;
        }

        enum FontKind { Missing, Current, Legacy, Foreign }

        static FontKind Classify(string fntPath)
        {
            if (!File.Exists(fntPath)) return FontKind.Missing;
            try
            {
                using var reader = new StreamReader(fntPath);
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    line = line.Trim();
                    if (!line.StartsWith("info ", StringComparison.Ordinal)) continue;
                    if (line.Contains("charset=\"" + GeneratedTag + "\"", StringComparison.Ordinal)) return FontKind.Current;
                    if (line.Contains("charset=\"GE-DYN", StringComparison.Ordinal)) return FontKind.Legacy;
                    if (line.Contains("face=\"" + FontFamilyName + "\"", StringComparison.Ordinal)
                        && line.Contains("size=" + FontSizePx + " ", StringComparison.Ordinal)
                        && line.Contains("charset=\"\"", StringComparison.Ordinal))
                        return FontKind.Legacy;
                    return FontKind.Foreign;
                }
            }
            catch { }
            return FontKind.Foreign;
        }

        /// <summary>True when <paramref name="fntPath"/> was written by this generator (current or older version).</summary>
        public static bool IsGeneratedFont(string fntPath)
        {
            var k = Classify(fntPath);
            return k == FontKind.Current || k == FontKind.Legacy;
        }

        /// <summary>
        /// Make sure <c>Default.fnt</c>/<c>Default.png</c> exist in <paramref name="directory"/> and contain the
        /// full default character set (older ASCII-only files are regenerated). Fonts not made by this generator
        /// are left untouched. Returns the .fnt path.
        /// </summary>
        public static string Generate(string directory)
        {
            Directory.CreateDirectory(directory);
            string fntPath = Path.Combine(directory, "Default.fnt");
            string pngPath = Path.Combine(directory, "Default.png");
            var kind = Classify(fntPath);
            if (kind == FontKind.Foreign) return fntPath;
            if (kind == FontKind.Current && File.Exists(pngPath)) return fntPath;

#if XBOX_UWP
            if (kind != FontKind.Missing && File.Exists(pngPath)) return fntPath;
            throw new NotSupportedException("Default font atlas must be baked by the Xbox build (Data/Assets/Standard Assets/Fonts).");
#else
            var set = new List<int>(DefaultCodepoints);
            if (kind == FontKind.Legacy) set.AddRange(ReadGlyphIds(fntPath));
            lock (s_lock) set.AddRange(s_extra);
            var atlas = DynamicFontAtlas.Create(FontFamilyName, FontSizePx, set)
                        ?? throw new InvalidOperationException("Font atlas generation is not supported on this platform.");
            atlas.Save(fntPath, async: false);
            lock (s_lock) s_loaded.Remove(Path.GetFullPath(fntPath));
            Log.Info($"[DefaultFontGenerator] Generated default font atlas ({atlas.Font.Glyphs.Count} glyphs) at: {fntPath}");
            return fntPath;
#endif
        }

        static IEnumerable<int> ReadGlyphIds(string fntPath)
        {
            var ids = new List<int>();
            try
            {
                foreach (var raw in File.ReadLines(fntPath))
                {
                    var line = raw.TrimStart();
                    if (!line.StartsWith("char ", StringComparison.Ordinal)) continue;
                    int i = line.IndexOf("id=", StringComparison.Ordinal);
                    if (i < 0) continue;
                    i += 3;
                    int e = i;
                    while (e < line.Length && char.IsDigit(line[e])) e++;
                    if (int.TryParse(line.AsSpan(i, e - i), out int id)) ids.Add(id);
                }
            }
            catch { }
            return ids;
        }

        /// <summary>
        /// Load a generated font with a growable atlas. Cached per path, so every text using the default font
        /// shares one atlas. Older ASCII-only files are upgraded (and rewritten in the editor).
        /// </summary>
        public static BitmapFont? LoadGeneratedFont(string fntPath)
        {
            string full = Path.GetFullPath(fntPath);
            lock (s_lock)
            {
                if (s_loaded.TryGetValue(full, out var cached)) return cached;
            }

            BitmapFont? font = null;
            var kind = Classify(full);
            if (kind == FontKind.Missing) return null;
            string png = Path.Combine(Path.GetDirectoryName(full) ?? "", Path.GetFileNameWithoutExtension(full) + ".png");

            if (kind == FontKind.Legacy && DynamicFontAtlas.IsSupported)
            {
                var set = new List<int>(DefaultCodepoints);
                set.AddRange(ReadGlyphIds(full));
                lock (s_lock) set.AddRange(s_extra);
                var atlas = DynamicFontAtlas.Create(FontFamilyName, FontSizePx, set);
                if (atlas != null)
                {
                    font = atlas.Font;
                    atlas.FntPath = full;
                    if (DynamicFontAtlas.PersistDynamicGlyphs)
                    {
                        try { atlas.Save(full, async: false); }
                        catch (Exception ex) { Log.Warning($"[DefaultFontGenerator] Could not upgrade '{full}': {ex.Message}"); }
                    }
                }
            }

            if (font == null)
            {
                if (!File.Exists(png)) return null;
                font = BitmapFont.Load(full, cacheAtlas: false);
                if (kind != FontKind.Foreign)
                {
                    var atlas = DynamicFontAtlas.Attach(font, full);
                    if (atlas != null)
                    {
                        int[] extra;
                        lock (s_lock) { extra = new int[s_extra.Count]; s_extra.CopyTo(extra); }
                        if (extra.Length > 0) atlas.AddGlyphs(extra);
                    }
                }
            }

            lock (s_lock)
            {
                if (s_loaded.TryGetValue(full, out var raced)) return raced;
                s_loaded[full] = font;
            }
            return font;
        }

        /// <summary>
        /// Add characters to every generated font atlas, including fonts loaded later. Use this for text that
        /// should be ready before it is first drawn (e.g. a localisation table). Loaded atlases bake them on the
        /// next UI render, or immediately via <see cref="FlushPendingGlyphs"/>.
        /// </summary>
        public static void AddCharacters(string characters)
        {
            if (string.IsNullOrEmpty(characters)) return;
            var cps = new List<int>(characters.Length);
            for (int i = 0; i < characters.Length; i++)
            {
                int cp = characters[i];
                if (char.IsHighSurrogate(characters[i]) && i + 1 < characters.Length && char.IsLowSurrogate(characters[i + 1]))
                {
                    cp = char.ConvertToUtf32(characters[i], characters[i + 1]);
                    i++;
                }
                cps.Add(cp);
            }
            List<BitmapFont> fonts;
            lock (s_lock)
            {
                foreach (var cp in cps) s_extra.Add(cp);
                fonts = new List<BitmapFont>(s_loaded.Values);
            }
            foreach (var f in fonts)
            {
                if (f.Dynamic == null) continue;
                foreach (var cp in cps) f.Dynamic.Request(cp);
            }
        }

        /// <summary>Bake characters queued by text drawn since the last flush. The canvas renderer calls this each frame.</summary>
        public static int FlushPendingGlyphs() => DynamicFontAtlas.FlushAllPending();

        /// <summary>Forget loaded fonts and extra characters (tests / project switch).</summary>
        public static void ResetCache(bool clearExtraCharacters = false)
        {
            lock (s_lock)
            {
                s_loaded.Clear();
                if (clearExtraCharacters) s_extra.Clear();
            }
        }

        /// <summary>Folder holding the project's default font (Assets/Standard Assets/Fonts, or the legacy root folder).</summary>
        public static string? DefaultFontDirectory(Project? proj)
        {
            if (proj == null) return null;
            var underAssets = Path.Combine(proj.AssetsPath, "Standard Assets", "Fonts");
            var legacyRoot = Path.Combine(proj.RootPath, "Standard Assets", "Fonts");
            if (File.Exists(Path.Combine(underAssets, "Default.fnt"))) return underAssets;
            if (File.Exists(Path.Combine(legacyRoot, "Default.fnt"))) return legacyRoot;
            return Directory.Exists(underAssets) || !Directory.Exists(legacyRoot) ? underAssets : legacyRoot;
        }

        /// <summary>Load (generating or upgrading if needed) the default font in <paramref name="directory"/>.</summary>
        public static BitmapFont? LoadDefaultFont(string directory)
        {
            string fnt = Path.Combine(directory, "Default.fnt");
            if (!File.Exists(fnt) || !File.Exists(Path.Combine(directory, "Default.png")))
            {
                try { Generate(directory); }
                catch (Exception ex)
                {
                    Log.Warning($"[DefaultFontGenerator] Failed to generate default font: {ex.Message}");
                    return null;
                }
            }
            if (!IsGeneratedFont(fnt))
            {
                try { return BitmapFont.Load(fnt); }
                catch (Exception ex) { Log.Warning($"[DefaultFontGenerator] Failed to load '{fnt}': {ex.Message}"); return null; }
            }
            return LoadGeneratedFont(fnt);
        }

        /// <summary>
        /// Ensure the default font exists in the project's Assets/Standard Assets/Fonts/ directory
        /// (or legacy root Standard Assets/Fonts/).
        /// Returns the path to the .fnt file, or null if generation failed.
        /// </summary>
        public static string? EnsureDefaultFont()
        {
            try
            {
                var dir = DefaultFontDirectory(ProjectService.Current);
                return dir == null ? null : Generate(dir);
            }
            catch (Exception ex)
            {
                Log.Warning($"[DefaultFontGenerator] Failed to generate default font: {ex.Message}");
                return null;
            }
        }
    }
}
