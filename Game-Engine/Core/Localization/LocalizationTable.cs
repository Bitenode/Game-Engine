#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Game_Engine.Core
{
    /// <summary>
    /// One string table: key → text per language. Loaded from
    /// <c>*.strings.csv</c> (header <c>key,en,fr,...</c>, one row per key, RFC 4180 quoting) or
    /// <c>*.strings.json</c> (<c>{"language":"fr","strings":{"key":"text"}}</c> or <c>{"en":{...},"fr":{...}}</c>).
    /// </summary>
    public sealed class LocalizationTable
    {
        public const string CsvSuffix = ".strings.csv";
        public const string JsonSuffix = ".strings.json";

        /// <summary>Source file, or null for tables built in code.</summary>
        public string? SourcePath { get; set; }

        /// <summary>Language codes in column order.</summary>
        public List<string> Languages { get; } = new();

        /// <summary>Keys in file order.</summary>
        public List<string> Keys { get; } = new();

        readonly Dictionary<string, Dictionary<string, string>> _byLanguage = new(StringComparer.OrdinalIgnoreCase);

        public static bool IsTablePath(string path)
            => path.EndsWith(CsvSuffix, StringComparison.OrdinalIgnoreCase)
               || path.EndsWith(JsonSuffix, StringComparison.OrdinalIgnoreCase);

        /// <summary>Text for <paramref name="key"/> in <paramref name="language"/>; false when missing or empty.</summary>
        public bool TryGet(string language, string key, out string value)
        {
            value = "";
            if (!_byLanguage.TryGetValue(language, out var map)) return false;
            if (!map.TryGetValue(key, out var v) || string.IsNullOrEmpty(v)) return false;
            value = v;
            return true;
        }

        public string Get(string language, string key)
            => TryGet(language, key, out var v) ? v : "";

        /// <summary>Set (or add) one entry. Adds the language column and key row when new.</summary>
        public void Set(string language, string key, string value)
        {
            language = (language ?? "").Trim();
            key = (key ?? "").Trim();
            if (language.Length == 0 || key.Length == 0) return;
            if (!_byLanguage.TryGetValue(language, out var map))
            {
                _byLanguage[language] = map = new Dictionary<string, string>(StringComparer.Ordinal);
                Languages.Add(language);
            }
            if (!Keys.Contains(key, StringComparer.Ordinal)) Keys.Add(key);
            map[key] = value ?? "";
        }

        public void AddLanguage(string language)
        {
            language = (language ?? "").Trim();
            if (language.Length == 0 || _byLanguage.ContainsKey(language)) return;
            _byLanguage[language] = new Dictionary<string, string>(StringComparer.Ordinal);
            Languages.Add(language);
        }

        public void RemoveKey(string key)
        {
            Keys.Remove(key);
            foreach (var map in _byLanguage.Values) map.Remove(key);
        }

        /// <summary>Rename a key in place (keeps row order and every translation). False if the new key exists.</summary>
        public bool RenameKey(string oldKey, string newKey)
        {
            newKey = (newKey ?? "").Trim();
            int i = Keys.IndexOf(oldKey);
            if (i < 0 || newKey.Length == 0 || Keys.Contains(newKey, StringComparer.Ordinal)) return false;
            Keys[i] = newKey;
            foreach (var map in _byLanguage.Values)
            {
                if (!map.Remove(oldKey, out var v)) continue;
                map[newKey] = v;
            }
            return true;
        }

        // ---------------------------------------------------------------- load

        public static LocalizationTable Load(string path)
        {
            var text = File.ReadAllText(path);
            var t = path.EndsWith(JsonSuffix, StringComparison.OrdinalIgnoreCase) ? ParseJson(text) : ParseCsv(text);
            t.SourcePath = path;
            return t;
        }

        /// <summary>Parse CSV: first row is <c>key,lang1,lang2,...</c>. Rows whose key starts with <c>#</c> are comments.</summary>
        public static LocalizationTable ParseCsv(string text)
        {
            var table = new LocalizationTable();
            var rows = ReadCsvRows(text ?? "");
            if (rows.Count == 0) return table;

            var header = rows[0];
            var langs = new List<string>();
            for (int c = 1; c < header.Count; c++)
            {
                var lang = header[c].Trim();
                langs.Add(lang);
                if (lang.Length > 0) table.AddLanguage(lang);
            }

            for (int r = 1; r < rows.Count; r++)
            {
                var row = rows[r];
                if (row.Count == 0) continue;
                var key = row[0].Trim();
                if (key.Length == 0 || key.StartsWith("#", StringComparison.Ordinal)) continue;
                if (!table.Keys.Contains(key, StringComparer.Ordinal)) table.Keys.Add(key);
                for (int c = 1; c < row.Count && c - 1 < langs.Count; c++)
                {
                    if (langs[c - 1].Length == 0) continue;
                    table._byLanguage[langs[c - 1]][key] = row[c];
                }
            }
            return table;
        }

        /// <summary>Parse a JSON table (single-language or multi-language form).</summary>
        public static LocalizationTable ParseJson(string text)
        {
            var table = new LocalizationTable();
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return table;

            if (root.TryGetProperty("language", out var langEl) && langEl.ValueKind == JsonValueKind.String
                && root.TryGetProperty("strings", out var strings) && strings.ValueKind == JsonValueKind.Object)
            {
                var lang = langEl.GetString() ?? "";
                table.AddLanguage(lang);
                foreach (var p in strings.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String) table.Set(lang, p.Name, p.Value.GetString() ?? "");
                return table;
            }

            foreach (var langProp in root.EnumerateObject())
            {
                if (langProp.Value.ValueKind != JsonValueKind.Object) continue;
                table.AddLanguage(langProp.Name);
                foreach (var p in langProp.Value.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String) table.Set(langProp.Name, p.Name, p.Value.GetString() ?? "");
            }
            return table;
        }

        // ---------------------------------------------------------------- save

        /// <summary>CSV text with a <c>key,lang...</c> header (fields quoted when needed).</summary>
        public string ToCsv()
        {
            var sb = new StringBuilder();
            sb.Append("key");
            foreach (var l in Languages) sb.Append(',').Append(Quote(l));
            sb.Append("\r\n");
            foreach (var k in Keys)
            {
                sb.Append(Quote(k));
                foreach (var l in Languages)
                    sb.Append(',').Append(Quote(Get(l, k)));
                sb.Append("\r\n");
            }
            return sb.ToString();
        }

        /// <summary>Multi-language JSON form <c>{"en":{...},"fr":{...}}</c>.</summary>
        public string ToJson()
        {
            var root = new Dictionary<string, Dictionary<string, string>>();
            foreach (var l in Languages)
            {
                var map = new Dictionary<string, string>();
                foreach (var k in Keys) map[k] = Get(l, k);
                root[l] = map;
            }
            return JsonSerializer.Serialize(root, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
        }

        public void Save(string? path = null)
        {
            path ??= SourcePath ?? throw new InvalidOperationException("No path to save the table to.");
            var text = path.EndsWith(JsonSuffix, StringComparison.OrdinalIgnoreCase) ? ToJson() : ToCsv();
            // BOM so Excel opens accented text as UTF-8.
            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetPreamble()
                .Concat(Encoding.UTF8.GetBytes(text)).ToArray();
            IO.AtomicFile.WriteAllBytesAtomic(path, bytes);
            SourcePath = path;
        }

        static string Quote(string s)
        {
            s ??= "";
            if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0 && s.Trim() == s) return s;
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }

        static List<List<string>> ReadCsvRows(string text)
        {
            var rows = new List<List<string>>();
            var row = new List<string>();
            var field = new StringBuilder();
            bool inQuotes = false, fieldStarted = false;
            int i = 0;
            if (text.Length > 0 && text[0] == '\uFEFF') i = 1;

            void EndField()
            {
                row.Add(field.ToString());
                field.Clear();
                fieldStarted = false;
            }
            void EndRow()
            {
                EndField();
                if (!(row.Count == 1 && row[0].Length == 0)) rows.Add(row);
                row = new List<string>();
            }

            for (; i < text.Length; i++)
            {
                char c = text[i];
                if (inQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                        else inQuotes = false;
                    }
                    else field.Append(c);
                    continue;
                }
                switch (c)
                {
                    case '"' when !fieldStarted || field.Length == 0:
                        inQuotes = true;
                        fieldStarted = true;
                        break;
                    case ',':
                        EndField();
                        break;
                    case '\r':
                        if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                        EndRow();
                        break;
                    case '\n':
                        EndRow();
                        break;
                    default:
                        field.Append(c);
                        fieldStarted = true;
                        break;
                }
            }
            if (field.Length > 0 || row.Count > 0) EndRow();
            return rows;
        }
    }
}
