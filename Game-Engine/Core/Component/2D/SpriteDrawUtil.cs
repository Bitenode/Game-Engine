#nullable enable
using System;
using System.IO;
using Avalonia.Media;

namespace Game_Engine.Core.Component
{
    /// <summary>Shared mesh/material helpers for <see cref="SpriteRenderer"/> and <see cref="Tilemap"/>.</summary>
    static class SpriteDrawUtil
    {
        public static Texture2D? TryLoadTexture(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                string resolved = path;
                if (!Path.IsPathRooted(resolved))
                {
                    var proj = ProjectService.Current;
                    if (proj != null)
                    {
                        var underRoot = Path.GetFullPath(Path.Combine(proj.RootPath, resolved));
                        if (File.Exists(underRoot)) resolved = underRoot;
                        else if (!string.IsNullOrWhiteSpace(proj.AssetsPath))
                        {
                            var underAssets = Path.GetFullPath(Path.Combine(proj.AssetsPath, resolved));
                            if (File.Exists(underAssets)) resolved = underAssets;
                        }
                    }
                }
                var tex = Texture2D.FromFile(resolved);
                Game_Engine.Core.Rendering.TextureImportSettings.RegisterSpriteUsage(tex.SourcePath ?? resolved);
                return tex;
            }
            catch (Exception ex)
            {
                Log.Warning("[2D] Texture load failed: " + path + " — " + ex.Message);
                return null;
            }
        }

        public static Material MakeSpriteMaterial(Texture2D? tex, string? sourcePath, Color tint, float opacity)
        {
            var mat = new Material
            {
                Name = "Sprite2D",
                Lit = false,
                Transparent = tex != null || opacity < 0.999f,
                BaseColor = Color.FromArgb(
                    (byte)Math.Clamp((int)(tint.A * opacity), 0, 255),
                    tint.R, tint.G, tint.B)
            };
            if (tex != null)
            {
                mat.Textures.Add(new RuntimeTexSlot
                {
                    Texture = tex,
                    Usage = "Albedo",
                    SourcePath = sourcePath,
                    FaceMask = -1
                });
            }
            return mat;
        }

        public static void ApplyRenderer(MeshRenderer mr, Material mat, Color tint, float opacity)
        {
            mr.Material = mat;
            mr.Color = Color.FromArgb(
                (byte)Math.Clamp((int)(tint.A * Math.Clamp(opacity, 0f, 1f)), 0, 255),
                tint.R, tint.G, tint.B);
            mr.CastShadows = false;
            mr.ReceiveShadows = false;
            mr.DoubleSided = true;
        }
    }
}
