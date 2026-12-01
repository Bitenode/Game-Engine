using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Game_Engine.Core.Rendering
{
    public sealed class MaterialPropertyValue
    {
        public ShaderPropType Type;
        public float[] Floats;      // 1..4 for Float/Range/Vector/Color (RGBA)
        public int Int;
        public bool Bool;
        public string TexturePath;  // project-relative for Texture2D
    }

    /// <summary>
    /// .material asset: references a ShaderAsset and stores values by property name.
    /// </summary>
    public sealed class MaterialAsset
    {
        public const int CurrentFormatVersion = 1;

        private static readonly JsonSerializerOptions s_json = new()
        {
            WriteIndented = true,
            IncludeFields = true,
            PropertyNameCaseInsensitive = true
        };

        public int Version = CurrentFormatVersion;
        public string Name;
        public string ShaderPath;  // project-relative path to .shader
        public Dictionary<string, MaterialPropertyValue> Properties = new Dictionary<string, MaterialPropertyValue>(StringComparer.Ordinal);

        public static MaterialAsset Load(string absPath)
        {
            var json = Game_Engine.Core.IO.AtomicFile.ReadAllTextWithBackupFallback(absPath);
            var asset = JsonSerializer.Deserialize<MaterialAsset>(json, s_json);
            if (asset != null && asset.Version > CurrentFormatVersion)
            {
                Log.Warning($"[MaterialAsset] '{Path.GetFileName(absPath)}' has format version {asset.Version} (supported: {CurrentFormatVersion}). Attempting to load anyway.");
            }
            return asset;
        }

        public static void Save(string absPath, MaterialAsset m)
        {
            if (m.Version <= 0) m.Version = CurrentFormatVersion;
            var json = JsonSerializer.Serialize(m, s_json);
            Game_Engine.Core.IO.AtomicFile.WriteAllTextAtomic(absPath, json);
        }
    }
}
