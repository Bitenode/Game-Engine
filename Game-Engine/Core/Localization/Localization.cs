#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Game_Engine.Core
{
    /// <summary>
    /// Runtime string lookup. Tables are every <c>*.strings.csv</c> / <c>*.strings.json</c> under the project
    /// <c>Assets</c> folder (see <see cref="LocalizationTable"/>). <see cref="Get(string)"/> falls back from
    /// <see cref="CurrentLanguage"/> to <see cref="DefaultLanguage"/>, then to the key itself.
    /// The project default language lives in <c>Assets/Localization/localization.settings.json</c> so it ships
    /// with builds; the player's own choice is saved per user (see <see cref="PreferencesPath"/>).
    /// </summary>
    public static class Localization
    {
        /// <summary>Project settings file, relative to the project root.</summary>
        public const string SettingsRelativePath = "Assets/Localization/localization.settings.json";

        static readonly object s_lock = new();
        static List<LocalizationTable>? s_tables;
        static readonly List<LocalizationTable> s_registered = new();
        static string? s_defaultLanguage;
        static string? s_current;
        static string? s_prefsOverride;

        /// <summary>Raised with the new language code when <see cref="CurrentLanguage"/> changes.</summary>
        public static event Action<string>? LanguageChanged;

        /// <summary>Project default language (settings file), <c>en</c> when unset.</summary>
        public static string DefaultLanguage
        {
            get
            {
                EnsureSettings();
                return s_defaultLanguage ?? "en";
            }
        }

        /// <summary>
        /// Language used by <see cref="Get(string)"/>. Setting it raises <see cref="LanguageChanged"/> and remembers
        /// the choice for the next run.
        /// </summary>
        public static string CurrentLanguage
        {
            get
            {
                EnsureSettings();
                return s_current ?? DefaultLanguage;
            }
            set => SetLanguage(value, persist: true);
        }

        /// <summary>Languages found in the loaded tables, default language first.</summary>
        public static IReadOnlyList<string> AvailableLanguages
        {
            get
            {
                var list = new List<string>();
                var def = DefaultLanguage;
                foreach (var t in Tables())
                    foreach (var l in t.Languages)
                        if (!list.Contains(l, StringComparer.OrdinalIgnoreCase)) list.Add(l);
                list.Sort(StringComparer.OrdinalIgnoreCase);
                int i = list.FindIndex(l => string.Equals(l, def, StringComparison.OrdinalIgnoreCase));
                if (i > 0) { var d = list[i]; list.RemoveAt(i); list.Insert(0, d); }
                if (list.Count == 0) list.Add(def);
                return list;
            }
        }

        /// <summary>Loaded tables (project files plus tables added with <see cref="RegisterTable"/>).</summary>
        public static IReadOnlyList<LocalizationTable> LoadedTables => Tables();

        /// <summary>
        /// Where the player's language choice is saved. Player builds use the user's local app-data folder;
        /// the editor uses <c>&lt;project&gt;/Saves/Prefs</c>. Assign to override (tests).
        /// </summary>
        public static string? PreferencesPath
        {
            get
            {
                if (s_prefsOverride != null) return s_prefsOverride;
                var proj = ProjectService.Current;
#if PLAYER
                var product = SafeName(proj?.Name ?? "Game");
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "GameEngine", "Prefs", product, "localization.json");
#else
                if (proj == null || string.IsNullOrWhiteSpace(proj.RootPath)) return null;
                return Path.Combine(proj.RootPath, "Saves", "Prefs", "localization.json");
#endif
            }
            set => s_prefsOverride = value;
        }

        /// <summary>Absolute settings path for the open project, or null.</summary>
        public static string? SettingsPath
        {
            get
            {
                var root = ProjectService.Current?.RootPath;
                return string.IsNullOrWhiteSpace(root) ? null : Path.Combine(root, SettingsRelativePath.Replace('/', Path.DirectorySeparatorChar));
            }
        }

        // ---------------------------------------------------------------- lookup

        /// <summary>Localized text for <paramref name="key"/>; the key itself when no table has it.</summary>
        public static string Get(string key) => Get(key, key);

        /// <summary>Localized text for <paramref name="key"/>; <paramref name="fallback"/> when no table has it.</summary>
        public static string Get(string key, string fallback)
            => TryGet(key, out var v) ? v : fallback;

        /// <summary><see cref="string.Format(IFormatProvider, string, object[])"/> over the localized text.</summary>
        public static string Format(string key, params object[] args)
        {
            var pattern = Get(key);
            try { return string.Format(CultureInfo.CurrentCulture, pattern, args); }
            catch (FormatException) { return pattern; }
        }

        /// <summary>Current language, then default language. False when neither has a non-empty entry.</summary>
        public static bool TryGet(string key, out string value)
        {
            value = "";
            if (string.IsNullOrEmpty(key)) return false;
            var tables = Tables();
            var cur = CurrentLanguage;
            foreach (var t in tables)
                if (t.TryGet(cur, key, out value)) return true;
            var def = DefaultLanguage;
            if (!string.Equals(def, cur, StringComparison.OrdinalIgnoreCase))
                foreach (var t in tables)
                    if (t.TryGet(def, key, out value)) return true;
            value = "";
            return false;
        }

        /// <summary>Text for one specific language without fallback (editor previews).</summary>
        public static string? GetExact(string language, string key)
        {
            foreach (var t in Tables())
                if (t.TryGet(language, key, out var v)) return v;
            return null;
        }

        public static bool HasKey(string key) => TryGet(key, out _);

        /// <summary>Step to the next language in <see cref="AvailableLanguages"/> (wraps). Returns the new language.</summary>
        public static string CycleLanguage()
        {
            var langs = AvailableLanguages;
            if (langs.Count == 0) return CurrentLanguage;
            int i = -1;
            for (int k = 0; k < langs.Count; k++)
                if (string.Equals(langs[k], CurrentLanguage, StringComparison.OrdinalIgnoreCase)) { i = k; break; }
            CurrentLanguage = langs[(i + 1) % langs.Count];
            return CurrentLanguage;
        }

        /// <summary>Native display name for a language code (<c>fr</c> → <c>Français</c>).</summary>
        public static string GetDisplayName(string code)
        {
            try
            {
                var ci = CultureInfo.GetCultureInfo(code);
                var name = ci.NativeName;
                if (string.IsNullOrEmpty(name)) return code;
                return char.ToUpper(name[0], ci) + name.Substring(1);
            }
            catch
            {
                return code;
            }
        }

        // ---------------------------------------------------------------- mutation

        /// <summary>Change the language. <paramref name="persist"/> saves the choice as the player preference.</summary>
        public static void SetLanguage(string? language, bool persist)
        {
            EnsureSettings();
            var lang = string.IsNullOrWhiteSpace(language) ? DefaultLanguage : language.Trim();
            bool changed;
            lock (s_lock)
            {
                changed = !string.Equals(s_current ?? DefaultLanguage, lang, StringComparison.OrdinalIgnoreCase);
                s_current = lang;
            }
            if (persist) SavePreference(lang);
            if (changed) RaiseChanged(lang);
        }

        /// <summary>Set and save the project default language (editor).</summary>
        public static void SetDefaultLanguage(string language, bool save = true)
        {
            var lang = string.IsNullOrWhiteSpace(language) ? "en" : language.Trim();
            var before = CurrentLanguage;
            lock (s_lock) s_defaultLanguage = lang;
            if (save)
            {
                var path = SettingsPath;
                if (path != null)
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        var json = JsonSerializer.Serialize(new SettingsDto { DefaultLanguage = lang },
                            new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                        IO.AtomicFile.WriteAllTextAtomic(path, json, keepBackup: false);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning("[Localization] Could not save settings: " + ex.Message);
                    }
                }
            }
            if (!string.Equals(before, CurrentLanguage, StringComparison.OrdinalIgnoreCase))
                RaiseChanged(CurrentLanguage);
        }

        /// <summary>Add a table in code (tests, generated content). It survives <see cref="Reload"/>.</summary>
        public static void RegisterTable(LocalizationTable table)
        {
            if (table == null) return;
            lock (s_lock)
            {
                s_registered.Add(table);
                s_tables = null;
            }
            RaiseChanged(CurrentLanguage);
        }

        public static void UnregisterAllTables()
        {
            lock (s_lock)
            {
                s_registered.Clear();
                s_tables = null;
            }
        }

        /// <summary>
        /// Forget loaded tables and settings; they are read again on next use. Raises
        /// <see cref="LanguageChanged"/> so visible text refreshes after a table edit.
        /// </summary>
        public static void Reload()
        {
            lock (s_lock)
            {
                s_tables = null;
                s_defaultLanguage = null;
                s_current = null;
            }
            RaiseChanged(CurrentLanguage);
        }

        /// <summary>Drop cached tables only (after editing a table file); keeps the current language.</summary>
        public static void ReloadTables()
        {
            lock (s_lock) s_tables = null;
            RaiseChanged(CurrentLanguage);
        }

        // ---------------------------------------------------------------- internals

        sealed class SettingsDto
        {
            public string DefaultLanguage { get; set; } = "en";
        }

        sealed class PrefsDto
        {
            public string Language { get; set; } = "";
        }

        static void RaiseChanged(string lang)
        {
            var h = LanguageChanged;
            if (h == null) return;
            foreach (Action<string> d in h.GetInvocationList())
            {
                try { d(lang); }
                catch (Exception ex) { Log.Warning("[Localization] LanguageChanged handler failed: " + ex.Message); }
            }
        }

        static void EnsureSettings()
        {
            if (s_defaultLanguage != null) return;
            string def = "en";
            var path = SettingsPath;
            try
            {
                if (path != null && File.Exists(path))
                {
                    var dto = JsonSerializer.Deserialize<SettingsDto>(File.ReadAllText(path),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (!string.IsNullOrWhiteSpace(dto?.DefaultLanguage)) def = dto!.DefaultLanguage.Trim();
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[Localization] Could not read settings: " + ex.Message);
            }

            string? pref = null;
            try
            {
                var prefs = PreferencesPath;
                if (prefs != null && File.Exists(prefs))
                {
                    var dto = JsonSerializer.Deserialize<PrefsDto>(File.ReadAllText(prefs),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (!string.IsNullOrWhiteSpace(dto?.Language)) pref = dto!.Language.Trim();
                }
            }
            catch { }

            lock (s_lock)
            {
                s_defaultLanguage ??= def;
                s_current ??= pref;
            }
        }

        static void SavePreference(string lang)
        {
            try
            {
                var path = PreferencesPath;
                if (path == null) return;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(new PrefsDto { Language = lang }));
            }
            catch (Exception ex)
            {
                Log.Warning("[Localization] Could not save language preference: " + ex.Message);
            }
        }

        static List<LocalizationTable> Tables()
        {
            var cached = s_tables;
            if (cached != null) return cached;

            var list = new List<LocalizationTable>();
            var assets = ProjectService.Current?.AssetsPath;
            if (!string.IsNullOrWhiteSpace(assets) && Directory.Exists(assets))
            {
                foreach (var file in FindTableFiles(assets))
                {
                    try { list.Add(LocalizationTable.Load(file)); }
                    catch (Exception ex) { Log.Warning($"[Localization] Could not read '{file}': {ex.Message}"); }
                }
            }
            lock (s_lock)
            {
                list.AddRange(s_registered);
                s_tables = list;
            }
            return list;
        }

        /// <summary>Table files under <paramref name="assetsRoot"/>, sorted by path.</summary>
        public static List<string> FindTableFiles(string assetsRoot)
        {
            var files = new List<string>();
            try
            {
                foreach (var f in Directory.EnumerateFiles(assetsRoot, "*.strings.*", SearchOption.AllDirectories))
                    if (LocalizationTable.IsTablePath(f)) files.Add(f);
            }
            catch { }
            files.Sort(StringComparer.OrdinalIgnoreCase);
            return files;
        }

        static string SafeName(string s)
        {
            var chars = s.Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_').ToArray();
            var r = new string(chars).Trim('_');
            return r.Length == 0 ? "Game" : r;
        }
    }
}
