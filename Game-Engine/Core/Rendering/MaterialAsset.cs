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
            if (asset != null
                && !Game_Engine.Core.IO.FormatVersionGuard.NoteLoaded(absPath, asset.Version, CurrentFormatVersion, "MaterialAsset")
                && Migrations.NeedsMigration(asset.Version))
                asset = JsonSerializer.Deserialize<MaterialAsset>(Migrations.MigrateJson(json, asset.Version), s_json) ?? asset;
            return asset;
        }

        /// <summary>Upgrade steps for older .material files.</summary>
        public static readonly Game_Engine.Core.IO.FormatMigrations Migrations = new("MaterialAsset", CurrentFormatVersion);

        public static void Save(string absPath, MaterialAsset m)
        {
            var target = Game_Engine.Core.IO.FormatVersionGuard.ResolveSavePath(absPath, CurrentFormatVersion, "MaterialAsset");
            if (m.Version <= 0 || m.Version > CurrentFormatVersion) m.Version = CurrentFormatVersion;
            var json = JsonSerializer.Serialize(m, s_json);
            Game_Engine.Core.IO.AtomicFile.WriteAllTextAtomic(target, json);
        }
    }
}
