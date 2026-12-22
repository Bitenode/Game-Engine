using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Game_Engine.Core.Rendering
{
    public enum ShaderPropType
    {
        Float, Range, Color, Vector2, Vector3, Vector4, Int, Bool, Texture2D
    }

    public sealed class ShaderPropertyDecl
    {
        public string Name;            // e.g. "_BaseColor"
        public ShaderPropType Type;    // typed property
        public float Min;              // for Range
        public float Max;              // for Range
        public float[] Default;        // floats (len depends on type); for Color store RGBA
        public string DefaultTexture;  // for Texture2D
        public string Tooltip;
    }

    /// <summary>
    /// Describes a shader "technique" and its property schema.
    /// Technique is a lightweight tag the engine understands, e.g. "Unlit/Color", "Lit/Standard".
    /// </summary>
    public sealed class ShaderAsset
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
        public string Technique;                 // "Unlit/Color", "Lit/Standard", etc.
        public List<ShaderPropertyDecl> Properties = new List<ShaderPropertyDecl>();

        public static ShaderAsset Load(string absPath)
        {
            var json = Game_Engine.Core.IO.AtomicFile.ReadAllTextWithBackupFallback(absPath);
            var asset = JsonSerializer.Deserialize<ShaderAsset>(json, s_json);
            if (asset != null
                && !Game_Engine.Core.IO.FormatVersionGuard.NoteLoaded(absPath, asset.Version, CurrentFormatVersion, "ShaderAsset")
                && Migrations.NeedsMigration(asset.Version))
                asset = JsonSerializer.Deserialize<ShaderAsset>(Migrations.MigrateJson(json, asset.Version), s_json) ?? asset;
            return asset;
        }

        /// <summary>Upgrade steps for older .shader files.</summary>
        public static readonly Game_Engine.Core.IO.FormatMigrations Migrations = new("ShaderAsset", CurrentFormatVersion);

        public static void Save(string absPath, ShaderAsset sa)
        {
            var target = Game_Engine.Core.IO.FormatVersionGuard.ResolveSavePath(absPath, CurrentFormatVersion, "ShaderAsset");
            if (sa.Version <= 0 || sa.Version > CurrentFormatVersion) sa.Version = CurrentFormatVersion;
            var json = JsonSerializer.Serialize(sa, s_json);
            Game_Engine.Core.IO.AtomicFile.WriteAllTextAtomic(target, json);
        }
    }
}
