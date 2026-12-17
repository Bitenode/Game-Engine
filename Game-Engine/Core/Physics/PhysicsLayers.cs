#nullable enable
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Game_Engine.Core.Physics
{
    /// <summary>
    /// Named layers (0–31) and a bidirectional collision matrix (Unity-style).
    /// Persists to <c>ProjectSettings/physics.layers.json</c>.
    /// Queries use <see cref="PhysicsLayerMask"/>; automatic body collisions also call <see cref="GetCollide"/>.
    /// </summary>
    public static class PhysicsLayers
    {
        public const int LayerCount = 32;
        public const string SettingsFileName = "physics.layers.json";

        static readonly string[] _names = new string[LayerCount];
        /// <summary>For layer i, bit j means i collides with j. Kept symmetric.</summary>
        static readonly int[] _matrix = new int[LayerCount];
        static bool _hooksRegistered;

        static PhysicsLayers()
        {
            ResetToDefaults();
            EnsureProjectHooks();
        }

        public static void EnsureProjectHooks()
        {
            if (_hooksRegistered) return;
            _hooksRegistered = true;
            ProjectService.ProjectOpened += () => TryLoadFromProject();
            ProjectService.ProjectClosed += ResetToDefaults;
        }

        public static void ResetToDefaults()
        {
            for (int i = 0; i < LayerCount; i++)
            {
                _names[i] = i switch
                {
                    0 => "Default",
                    1 => "TransparentFX",
                    2 => "Ignore Raycast",
                    3 => "Player",
                    4 => "Environment",
                    5 => "Water",
                    6 => "UI",
                    7 => "Projectile",
                    8 => "Enemy",
                    9 => "Trigger",
                    _ => $"Layer {i}"
                };
                _matrix[i] = -1; // collide with all
            }

            // Common starter: Ignore Raycast (2) does not collide with anything.
            IgnoreLayerCollision(2, 2, ignore: true);
            for (int other = 0; other < LayerCount; other++)
            {
                if (other == 2) continue;
                IgnoreLayerCollision(2, other, ignore: true);
            }

            // UI (6) does not collide with Default/Player/Enemy/Projectile by default.
            IgnoreLayerCollision(6, 0, true);
            IgnoreLayerCollision(6, 3, true);
            IgnoreLayerCollision(6, 7, true);
            IgnoreLayerCollision(6, 8, true);
        }

        public static string GetName(int layer)
        {
            int l = ClampLayer(layer);
            return _names[l] ?? $"Layer {l}";
        }

        public static void SetName(int layer, string? name)
        {
            int l = ClampLayer(layer);
            _names[l] = string.IsNullOrWhiteSpace(name) ? $"Layer {l}" : name.Trim();
        }

        /// <summary>Resolve a layer index by name (case-insensitive). Returns -1 if not found.</summary>
        public static int NameToLayer(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return -1;
            for (int i = 0; i < LayerCount; i++)
            {
                if (string.Equals(_names[i], name.Trim(), StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        /// <summary>Build a mask from one or more layer names (unknown names are skipped).</summary>
        public static int GetMask(params string[] layerNames)
        {
            int mask = 0;
            if (layerNames == null) return mask;
            foreach (var n in layerNames)
            {
                int idx = NameToLayer(n);
                if (idx >= 0) mask |= 1 << idx;
            }
            return mask;
        }

        public static bool GetCollide(int layerA, int layerB)
        {
            int a = ClampLayer(layerA);
            int b = ClampLayer(layerB);
            return (_matrix[a] & (1 << b)) != 0;
        }

        /// <summary>Set whether two layers collide. Always updates both directions.</summary>
        public static void IgnoreLayerCollision(int layerA, int layerB, bool ignore)
        {
            int a = ClampLayer(layerA);
            int b = ClampLayer(layerB);
            if (ignore)
            {
                _matrix[a] &= ~(1 << b);
                _matrix[b] &= ~(1 << a);
            }
            else
            {
                _matrix[a] |= 1 << b;
                _matrix[b] |= 1 << a;
            }
        }

        public static void SetCollide(int layerA, int layerB, bool collide)
            => IgnoreLayerCollision(layerA, layerB, ignore: !collide);

        /// <summary>Copy of the 32 matrix rows (each an include bitmask).</summary>
        public static int[] GetMatrixCopy()
        {
            var copy = new int[LayerCount];
            Array.Copy(_matrix, copy, LayerCount);
            return copy;
        }

        public static string[] GetNamesCopy()
        {
            var copy = new string[LayerCount];
            Array.Copy(_names, copy, LayerCount);
            return copy;
        }

        public static string? GetSettingsPathForCurrentProject()
        {
            var proj = ProjectService.Current;
            if (proj == null || string.IsNullOrWhiteSpace(proj.RootPath)) return null;
            var dir = Path.Combine(proj.RootPath, "ProjectSettings");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, SettingsFileName);
        }

        public static bool TryLoadFromProject()
        {
            var path = GetSettingsPathForCurrentProject();
            if (path == null || !File.Exists(path)) return false;
            try
            {
                var json = File.ReadAllText(path);
                var dto = JsonSerializer.Deserialize<PhysicsLayersDto>(json);
                if (dto == null) return false;
                ApplyDto(dto);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning($"[PhysicsLayers] Failed to load: {ex.Message}");
                return false;
            }
        }

        public static bool TrySaveToProject()
        {
            var path = GetSettingsPathForCurrentProject();
            if (path == null) return false;
            try
            {
                var dto = CaptureDto();
                var json = JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(path, json);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning($"[PhysicsLayers] Failed to save: {ex.Message}");
                return false;
            }
        }

        static void ApplyDto(PhysicsLayersDto dto)
        {
            if (dto.Names != null)
            {
                for (int i = 0; i < LayerCount && i < dto.Names.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(dto.Names[i]))
                        _names[i] = dto.Names[i]!.Trim();
                }
            }

            if (dto.Matrix != null && dto.Matrix.Length == LayerCount)
            {
                Array.Copy(dto.Matrix, _matrix, LayerCount);
            }
        }

        static PhysicsLayersDto CaptureDto() => new()
        {
            Version = 1,
            Names = GetNamesCopy(),
            Matrix = GetMatrixCopy()
        };

        static int ClampLayer(int layer) => layer < 0 ? 0 : (layer > 31 ? 31 : layer);

        sealed class PhysicsLayersDto
        {
            [JsonPropertyName("version")] public int Version { get; set; } = 1;
            [JsonPropertyName("names")] public string[]? Names { get; set; }
            [JsonPropertyName("matrix")] public int[]? Matrix { get; set; }
        }
    }
}
