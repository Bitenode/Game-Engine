using Assimp;
using Avalonia.Media;
using Game_Engine.Core.Rendering;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Game_Engine.Core
{
    public static partial class ProjectService
    {
        private static readonly Dictionary<string, ShaderAsset> s_shaderCache = new Dictionary<string, ShaderAsset>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, MaterialAsset> s_matCache = new Dictionary<string, MaterialAsset>(StringComparer.OrdinalIgnoreCase);

        /// <summary>One runtime <see cref="Material"/> per .material file; shared by all <see cref="MeshRenderer"/>s (read-only at draw time).</summary>
        static readonly Dictionary<string, Material> s_runtimeMaterialsByAbsPath = new(StringComparer.OrdinalIgnoreCase);
        static readonly object s_runtimeMaterialsLock = new();

        /// <summary>Absolute path to an existing material file on disk, or null.</summary>
        public static string? GetExistingMaterialAbsolutePath(string relOrAbs)
        {
            if (string.IsNullOrWhiteSpace(relOrAbs) || Current == null) return null;
            var root = Path.GetFullPath(Current.RootPath);
            var abs = Path.IsPathRooted(relOrAbs)
                ? Path.GetFullPath(relOrAbs)
                : Path.GetFullPath(Path.Combine(root, relOrAbs));
            return File.Exists(abs) ? abs : null;
        }

        /// <summary>Hit-only: material already loaded via <see cref="MaterialsLoad"/> or <see cref="CacheRuntimeMaterial"/>.</summary>
        public static Material? TryGetCachedRuntimeMaterial(string relOrAbs)
        {
            var abs = GetExistingMaterialAbsolutePath(relOrAbs);
            if (abs == null) return null;
            var key = Path.GetFullPath(abs);
            lock (s_runtimeMaterialsLock)
            {
                return s_runtimeMaterialsByAbsPath.TryGetValue(key, out var m) ? m : null;
            }
        }

        /// <summary>Register a material built from the asset pipeline so later <see cref="MaterialsLoad"/> / renderers reuse it.</summary>
        public static void CacheRuntimeMaterial(string relOrAbs, Material? material)
        {
            if (material == null) return;
            var abs = GetExistingMaterialAbsolutePath(relOrAbs);
            if (abs == null) return;
            var key = Path.GetFullPath(abs);
            lock (s_runtimeMaterialsLock)
            {
                if (!s_runtimeMaterialsByAbsPath.ContainsKey(key))
                    s_runtimeMaterialsByAbsPath[key] = material;
            }
        }

        /// <summary>Evict one or all cached runtime materials so edits on disk reload cleanly.</summary>
        public static void InvalidateCachedMaterial(string? relOrAbs = null)
        {
            if (string.IsNullOrWhiteSpace(relOrAbs))
            {
                lock (s_runtimeMaterialsLock) { s_runtimeMaterialsByAbsPath.Clear(); }
                s_matCache.Clear();
                return;
            }

            var abs = GetExistingMaterialAbsolutePath(relOrAbs);
            if (abs != null)
            {
                var key = Path.GetFullPath(abs);
                lock (s_runtimeMaterialsLock) { s_runtimeMaterialsByAbsPath.Remove(key); }
            }
            s_matCache.Remove(relOrAbs);
        }

        /// <summary>Define ENABLE_MATERIAL_TRACE in the project to log every MaterialsLoad (very noisy).</summary>
        [Conditional("ENABLE_MATERIAL_TRACE")]
        static void MaterialLoadTrace(string message) => Debug.WriteLine(message);


        public static ShaderAsset LoadShaderAsset(string rel)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(rel)) return null;
                ShaderAsset cached;
                if (s_shaderCache.TryGetValue(rel, out cached)) return cached;

                var abs = ToAbsolute(rel);
                if (!File.Exists(abs)) return null;
                var sa = ShaderAsset.Load(abs);
                s_shaderCache[rel] = sa;
                return sa;
            }
            catch { return null; }
        }

        public static MaterialAsset LoadMaterialAsset(string rel)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(rel)) return null;
                MaterialAsset cached;
                if (s_matCache.TryGetValue(rel, out cached)) return cached;

                var abs = ToAbsolute(rel);
                if (!File.Exists(abs)) return null;
                var ma = MaterialAsset.Load(abs);
                s_matCache[rel] = ma;
                return ma;
            }
            catch { return null; }
        }

        // Build a runtime Material from a project-relative or absolute .material path.
        public static Material MaterialsLoad(string relOrAbs)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(relOrAbs) || Current == null) return null;

                // Normalize to absolute
                string abs;
                var root = Path.GetFullPath(Current.RootPath);
                abs = Path.IsPathRooted(relOrAbs)
                    ? Path.GetFullPath(relOrAbs)
                    : Path.GetFullPath(Path.Combine(root, relOrAbs));

                if (!File.Exists(abs)) return null;

                string cacheKey = Path.GetFullPath(abs);
                lock (s_runtimeMaterialsLock)
                {
                    if (s_runtimeMaterialsByAbsPath.TryGetValue(cacheKey, out var master) && master != null
                        && master.Textures.Count > 0)
                        return master;
                }

                MaterialLoadTrace($"[MatTrace:MatLoad] request='{relOrAbs}' -> abs='{abs}'");

                var json = Game_Engine.Core.IO.AtomicFile.ReadAllTextWithBackupFallback(abs);
                using var doc = JsonDocument.Parse(json);
                var rootEl = doc.RootElement;

                if (rootEl.TryGetProperty("version", out var verEl) && verEl.TryGetInt32(out int matVer))
                    Game_Engine.Core.IO.FormatVersionGuard.NoteLoaded(abs, matVer, MaterialAsset.CurrentFormatVersion, "Material");

                // ---------- construct runtime Material ----------
                var m = new Material();
                m.Name = rootEl.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "Material") : "Material";
                MaterialLoadTrace($"[MatTrace:MatLoad] name='{m.Name}'");

                // ---------- parameters ----------
                if (rootEl.TryGetProperty("parameters", out var p) && p.ValueKind == JsonValueKind.Object)
                {
                    // Tint
                    if (p.TryGetProperty("Tint", out var tintEl))
                    {
                        if (tintEl.ValueKind == JsonValueKind.String)
                        {
                            if (TryParseHexColor(tintEl.GetString(), out var col))
                            {
                                m.BaseColor = col;
                                MaterialLoadTrace($"[MatTrace:MatLoad] param.Tint(hex) = {tintEl.GetString()}");
                            }
                        }
                        else if (tintEl.ValueKind == JsonValueKind.Array && tintEl.GetArrayLength() >= 4)
                        {
                            float r = (float)tintEl[0].GetDouble();
                            float g = (float)tintEl[1].GetDouble();
                            float b = (float)tintEl[2].GetDouble();
                            float a = (float)tintEl[3].GetDouble();
                            m.BaseColor = Color.FromArgb(ToByte(a * 255f), ToByte(r * 255f), ToByte(g * 255f), ToByte(b * 255f));
                            MaterialLoadTrace($"[MatTrace:MatLoad] param.Tint(array) = [{r},{g},{b},{a}]");
                        }
                    }

                    // Metallic
                    if (p.TryGetProperty("Metallic", out var metEl) && metEl.TryGetDouble(out var md))
                    {
                        m.Metallic = Clamp01((float)md);
                        MaterialLoadTrace($"[MatTrace:MatLoad] param.Metallic = {m.Metallic}");
                    }

                    // Roughness -> Smoothness (alias maintained in Material)
                    if (p.TryGetProperty("Roughness", out var rEl) && rEl.TryGetDouble(out var rd))
                    {
                        m.Smoothness = Clamp01(1f - (float)rd);
                        MaterialLoadTrace($"[MatTrace:MatLoad] param.Roughness = {(float)rd} -> Smoothness = {m.Smoothness}");
                    }
                    if (p.TryGetProperty("Smoothness", out var sEl) && sEl.TryGetDouble(out var sd))
                    {
                        m.Smoothness = Clamp01((float)sd);
                    }

                    // Transparent
                    if (p.TryGetProperty("Transparent", out var tEl))
                    {
                        m.Transparent = tEl.ValueKind == JsonValueKind.True;
                        MaterialLoadTrace($"[MatTrace:MatLoad] param.Transparent = {m.Transparent}");
                    }

                    // AlphaCutoff
                    if (p.TryGetProperty("AlphaCutoff", out var acEl) && acEl.TryGetDouble(out var acd))
                    {
                        m.AlphaCutoff = Clamp01((float)acd);
                        MaterialLoadTrace($"[MatTrace:MatLoad] param.AlphaCutoff = {m.AlphaCutoff}");
                    }

                    if (p.TryGetProperty("LumaClip", out var lcEl) && lcEl.TryGetDouble(out var lcd))
                    {
                        m.LumaClip = Clamp01((float)lcd);
                        MaterialLoadTrace($"[MatTrace:MatLoad] param.LumaClip = {m.LumaClip}");
                    }

                    if (p.TryGetProperty("EmissiveColor", out var emColEl) && emColEl.ValueKind == JsonValueKind.String
                        && TryParseHexColor(emColEl.GetString(), out var emCol))
                    {
                        m.EmissiveColor = emCol;
                    }
                    if (p.TryGetProperty("EmissiveIntensity", out var emIntEl) && emIntEl.TryGetDouble(out var emInt))
                    {
                        m.EmissiveIntensity = Math.Max(0f, (float)emInt);
                    }
                    if (p.TryGetProperty("NormalStrength", out var nsEl) && nsEl.TryGetDouble(out var ns))
                    {
                        m.NormalStrength = Math.Max(0f, (float)ns);
                    }
                }

                // ---------- dynamic shader properties ----------
                if (rootEl.TryGetProperty("properties", out var propsEl) && propsEl.ValueKind == JsonValueKind.Object)
                {
                    m.Properties.ReadFromJson(propsEl, root);
                }
                else if (rootEl.TryGetProperty("customProperties", out var customPropsEl) && customPropsEl.ValueKind == JsonValueKind.Object)
                {
                    m.Properties.ReadFromJson(customPropsEl, root);
                }
                else if (rootEl.TryGetProperty("Properties", out var assetPropsEl) && assetPropsEl.ValueKind == JsonValueKind.Object)
                {
                    m.Properties.ReadFromJson(assetPropsEl, root);
                }

                // ---------- textures -> RuntimeTexSlot list ----------
                // support both: 
                //  "textures": { "Albedo":"Assets/...", "Roughness":"...", "AmbientOcclusion":"..." }
                //  "textures": [ { "usage":"Albedo", "path":"Assets/..." }, ... ]
                if (rootEl.TryGetProperty("textures", out var tx))
                {
                    MaterialLoadTrace("[MatTrace:MatLoad] textures found, kind=" + tx.ValueKind);

                    void AddSlot(string usage, string rawPath)
                    {
                        if (string.IsNullOrWhiteSpace(rawPath)) return;
                        string absTex = ResolveToProjectAbs(rawPath);
                        bool exists = File.Exists(absTex);
                        MaterialLoadTrace($"[MatTrace:MatLoad] add '{usage}' raw='{rawPath}' -> abs='{absTex}' exists={exists}");
                        if (!exists) return;

                        try
                        {
                            var tex = Texture2D.FromFile(absTex);
                            var slot = new RuntimeTexSlot
                            {
                                Usage = NormalizeUsage(usage),
                                Texture = tex,
                                FaceMask = -1,
                                NoFlipV = false,
                                SourcePath = rawPath  // preserve for scene serialization
                            };
                            m.Textures.Add(slot);
                            MaterialLoadTrace($"[MatTrace:MatLoad]   +slot '{slot.Usage}' ({tex.Width}x{tex.Height})");
                        }
                        catch (Exception ex)
                        {
                            MaterialLoadTrace($"[MatTrace:MatLoad]   !failed to load '{absTex}': {ex.Message}");
                        }
                    }

                    if (tx.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var kv in tx.EnumerateObject())
                        {
                            var key = kv.Name;
                            var raw = kv.Value.ValueKind == JsonValueKind.String ? kv.Value.GetString() : null;
                            if (string.IsNullOrWhiteSpace(raw)) continue;
                            AddSlot(key, raw);
                        }
                    }
                    else if (tx.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in tx.EnumerateArray())
                        {
                            if (el.ValueKind != JsonValueKind.Object) continue;
                            string usage = el.TryGetProperty("usage", out var uEl) ? (uEl.GetString() ?? "") : "";
                            string raw = el.TryGetProperty("path", out var pEl) ? (pEl.GetString() ?? "") : "";
                            if (string.IsNullOrWhiteSpace(raw)) continue;
                            AddSlot(usage, raw);
                        }
                    }
                }
                else
                {
                    MaterialLoadTrace("[MatTrace:MatLoad] textures: (none)");
                }

                // ---------- sanity defaults ----------
                if (m.BaseColor.A == 0 && m.BaseColor.R == 0 && m.BaseColor.G == 0 && m.BaseColor.B == 0)
                    m.BaseColor = Colors.White;
                if (m.Smoothness < 0f) m.Smoothness = 0.5f;

                var guessDirs = new List<string>();
                string? walk = Path.GetDirectoryName(abs);
                for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(walk); depth++)
                {
                    string tdx = Path.Combine(walk, "textures");
                    if (Directory.Exists(tdx)) guessDirs.Add(tdx);
                    walk = Directory.GetParent(walk)?.FullName;
                }
                MaterialUtil.TryGuessMissingMapsByMaterialName(m, m.Name, guessDirs, root);

                MaterialUtil.TryBindColAlphaSiblingMaps(m, root);
                MaterialUtil.EnsureOpaqueFoliageCutout(m);

                // Read shader asset path from the material file
                if (rootEl.TryGetProperty("shader", out var shaderEl) && shaderEl.ValueKind == JsonValueKind.String)
                {
                    var shaderVal = shaderEl.GetString();
                    if (!string.IsNullOrWhiteSpace(shaderVal))
                    {
                        m.ShaderAssetPath = shaderVal;
                        MaterialLoadTrace($"[MatTrace:MatLoad] shader='{m.ShaderAssetPath}'");
                    }
                }

                m.Lit = true;

                MaterialLoadTrace($"[MatTrace:MatLoad] result: BaseColor={m.BaseColor}, Metallic={m.Metallic}, Smoothness={m.Smoothness}, Transparent={m.Transparent}, AlphaCutoff={m.AlphaCutoff}");
                MaterialLoadTrace($"[MatTrace:MatLoad] slots added: {m.Textures.Count}");

                lock (s_runtimeMaterialsLock)
                {
                    if (m.Textures.Count > 0)
                        s_runtimeMaterialsByAbsPath[cacheKey] = m;
                }

                return m;
            }
            catch (Exception ex)
            {
                MaterialLoadTrace("[MatTrace:MatLoad] ERROR " + ex.GetType().Name + ": " + ex.Message);
                return null;
            }

            // ---- local helpers ----
            static string ResolveToProjectAbs(string relOrAbsPath)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(relOrAbsPath)) return relOrAbsPath;
                    if (Path.IsPathRooted(relOrAbsPath)) return Path.GetFullPath(relOrAbsPath);
                    if (Current == null) return relOrAbsPath;
                    var root = Path.GetFullPath(Current.RootPath);
                    return Path.GetFullPath(Path.Combine(root, relOrAbsPath));
                }
                catch { return relOrAbsPath; }
            }

            static string NormalizeUsage(string u)
            {
                if (string.IsNullOrWhiteSpace(u)) return "Albedo";
                u = u.Trim().ToLowerInvariant();
                if (u.Contains("basecolor") || u.Contains("base") || u.Contains("albedo") || u.Contains("_maintex") || u.Contains("_basemap")) return "Albedo";
                if (u.Contains("normal")) return "Normal";
                if (u.Contains("rough") || u.Contains("smooth")) return "Roughness";
                if (u.Contains("metal")) return "Metallic";
                if (u.Contains("ambientocclusion") || u == "ao" || u.Contains("occl")) return "AmbientOcclusion";
                if (u.Contains("emiss")) return "Emissive";
                if (u.Contains("opacity") || u.Contains("alpha") || u.Contains("transp")) return "Opacity";
                if (u.Contains("spec")) return "Specular";
                return "Albedo";
            }
        }





        static float Clamp01(float v) { if (v < 0f) return 0f; if (v > 1f) return 1f; return v; }
        static byte ToByte(float v) { if (v < 0f) v = 0f; if (v > 255f) v = 255f; return (byte)(v + 0.5f); }

        static bool TryParseHexColor(string s, out Color c)
        {
            c = Colors.White;
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim();
            if (s[0] == '#') s = s.Substring(1);

            // ARGB (8) or RGB (6)
            try
            {
                if (s.Length == 8)
                {
                    byte a = byte.Parse(s.Substring(0, 2), NumberStyles.HexNumber);
                    byte r = byte.Parse(s.Substring(2, 2), NumberStyles.HexNumber);
                    byte g = byte.Parse(s.Substring(4, 2), NumberStyles.HexNumber);
                    byte b = byte.Parse(s.Substring(6, 2), NumberStyles.HexNumber);
                    c = Color.FromArgb(a, r, g, b);
                    return true;
                }
                if (s.Length == 6)
                {
                    byte r = byte.Parse(s.Substring(0, 2), NumberStyles.HexNumber);
                    byte g = byte.Parse(s.Substring(2, 2), NumberStyles.HexNumber);
                    byte b = byte.Parse(s.Substring(4, 2), NumberStyles.HexNumber);
                    c = Color.FromArgb(255, r, g, b);
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static void SaveMaterial(string absPath, Material m)
        {
            if (string.IsNullOrWhiteSpace(absPath) || m == null) return;
            var dir = Path.GetDirectoryName(absPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var writerOptions = new JsonWriterOptions { Indented = true };
            using var ms = new MemoryStream();
            using (var jw = new Utf8JsonWriter(ms, writerOptions))
            {
                jw.WriteStartObject();
                jw.WriteString("name", string.IsNullOrWhiteSpace(m.Name) ? "Material" : m.Name);
                jw.WriteString("type", "Material");
                jw.WriteNumber("version", 1);
                jw.WriteString("shader", m.ShaderAssetPath ?? "");

                jw.WritePropertyName("parameters");
                jw.WriteStartObject();
                jw.WriteString("Tint", MaterialPropertyBag.FormatHexColor(m.BaseColor));
                jw.WriteNumber("Metallic", Clamp01(m.Metallic));
                jw.WriteNumber("Roughness", Clamp01(m.Roughness));
                jw.WriteBoolean("Transparent", m.Transparent);
                jw.WriteNumber("AlphaCutoff", Clamp01(m.AlphaCutoff));
                if (m.LumaClip > 0f) jw.WriteNumber("LumaClip", Clamp01(m.LumaClip));
                if (m.EmissiveIntensity > 0f)
                {
                    jw.WriteString("EmissiveColor", MaterialPropertyBag.FormatHexColor(m.EmissiveColor));
                    jw.WriteNumber("EmissiveIntensity", m.EmissiveIntensity);
                }
                if (Math.Abs(m.NormalStrength - 1f) > 1e-4f)
                    jw.WriteNumber("NormalStrength", m.NormalStrength);
                jw.WriteEndObject();

                jw.WritePropertyName("textures");
                jw.WriteStartObject();
                if (m.Textures != null)
                {
                    var writtenTex = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < m.Textures.Count; i++)
                    {
                        var slot = m.Textures[i];
                        string? usage = null;
                        string? srcPath = null;
                        if (slot is RuntimeTexSlot rts) { usage = rts.Usage; srcPath = rts.SourcePath; }
                        else if (slot is MaterialTexture mt) { usage = mt.Usage.ToString(); srcPath = mt.SourcePath; }
                        if (!string.IsNullOrWhiteSpace(usage) && !string.IsNullOrWhiteSpace(srcPath) && writtenTex.Add(usage))
                            jw.WriteString(usage, srcPath);
                    }
                }
                jw.WriteEndObject();

                if (!m.Properties.IsEmpty)
                {
                    jw.WritePropertyName("properties");
                    m.Properties.WriteToJson(jw);
                }

                jw.WriteEndObject();
                jw.Flush();
            }

            var target = Game_Engine.Core.IO.FormatVersionGuard.ResolveSavePath(absPath, MaterialAsset.CurrentFormatVersion, "Material");
            Game_Engine.Core.IO.AtomicFile.WriteAllTextAtomic(target, System.Text.Encoding.UTF8.GetString(ms.ToArray()));
            InvalidateCachedMaterial(absPath);
            TouchModified();
        }

        public static string CreateNewMaterial(string name, string shaderRel, string folderRel = "Assets/Materials")
        {
            Directory.CreateDirectory(ToAbsolute(folderRel));

            var mat = new MaterialAsset();
            mat.Name = name;
            mat.ShaderPath = shaderRel;
            // seed defaults for Unlit/Color
            mat.Properties["_BaseColor"] = new MaterialPropertyValue
            {
                Type = ShaderPropType.Color,
                Floats = new float[] { 1f, 1f, 1f, 1f }
            };

            var rel = Path.Combine(folderRel, Safe(name) + ".material").Replace('\\', '/');
            MaterialAsset.Save(ToAbsolute(rel), mat);
            TouchModified();
            return rel;
        }

        public static string CreateNewUnlitColorShader(string name = "UnlitColor", string folderRel = "Assets/Shaders")
        {
            Directory.CreateDirectory(ToAbsolute(folderRel));
            var sa = new ShaderAsset();
            sa.Name = name;
            sa.Technique = "Unlit/Color";
            sa.Properties.Add(new ShaderPropertyDecl { Name = "_BaseColor", Type = ShaderPropType.Color, Default = new float[] { 1, 1, 1, 1 }, Tooltip = "Color (RGBA)" });
            sa.Properties.Add(new ShaderPropertyDecl { Name = "_MainTex", Type = ShaderPropType.Texture2D, DefaultTexture = null, Tooltip = "Optional base texture" });

            var rel = Path.Combine(folderRel, Safe(name) + ".shader").Replace('\\', '/');
            ShaderAsset.Save(ToAbsolute(rel), sa);
            TouchModified();
            return rel;
        }

        public static string CreateNewStandardShader(string name = "StandardLit", string folderRel = "Assets/Shaders")
        {
            Directory.CreateDirectory(ToAbsolute(folderRel));
            var sa = new ShaderAsset();
            sa.Name = name;
            sa.Technique = "Lit/Standard";
            sa.Properties.Add(new ShaderPropertyDecl { Name = "_BaseColor", Type = ShaderPropType.Color, Default = new float[] { 1, 1, 1, 1 }, Tooltip = "Albedo tint (RGBA)" });
            sa.Properties.Add(new ShaderPropertyDecl { Name = "_BaseMap", Type = ShaderPropType.Texture2D, Tooltip = "Albedo/Base texture" });
            sa.Properties.Add(new ShaderPropertyDecl { Name = "_Metallic", Type = ShaderPropType.Range, Min = 0, Max = 1, Default = new float[] { 0 } });
            sa.Properties.Add(new ShaderPropertyDecl { Name = "_Smoothness", Type = ShaderPropType.Range, Min = 0, Max = 1, Default = new float[] { 0.5f } });
            sa.Properties.Add(new ShaderPropertyDecl { Name = "_NormalMap", Type = ShaderPropType.Texture2D });
            sa.Properties.Add(new ShaderPropertyDecl { Name = "_AOMap", Type = ShaderPropType.Texture2D });

            var rel = Path.Combine(folderRel, Safe(name) + ".shader").Replace('\\', '/');
            ShaderAsset.Save(ToAbsolute(rel), sa);
            TouchModified();
            return rel;
        }

        private static string ToAbsolute(string projectRelative)
        {
            var proj = Current;
            if (proj == null) return Path.GetFullPath(projectRelative);
            if (Path.IsPathRooted(projectRelative)) return projectRelative;
            return Path.GetFullPath(Path.Combine(proj.RootPath, projectRelative));
        }

        private static string Safe(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "New";
            var chars = s.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                char ch = chars[i];
                if (!(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == ' ')) chars[i] = '_';
            }
            return new string(chars).Trim();
        }
    }
}
