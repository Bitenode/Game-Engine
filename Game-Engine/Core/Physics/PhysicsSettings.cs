#nullable enable
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SN = System.Numerics;

namespace Game_Engine.Core.Physics
{
    /// <summary>
    /// Project-wide simulation settings, persisted to <c>ProjectSettings/physics.json</c>.
    /// Applied at every Play start (editor and player) by <see cref="ApplyForPlay"/>.
    /// </summary>
    public static class PhysicsSettings
    {
        public const string SettingsFileName = "physics.json";

        /// <summary>Seconds per fixed step (default 1/60).</summary>
        public static float FixedTimestep { get; set; } = Time.DefaultFixedDeltaTime;

        /// <summary>Longest frame time fed to Update and the fixed-step accumulator.</summary>
        public static float MaximumDeltaTime { get; set; } = Time.DefaultMaximumDeltaTime;

        /// <summary>Fixed steps allowed per frame before leftover time is dropped.</summary>
        public static int MaximumFixedStepsPerFrame { get; set; } = Time.DefaultMaximumFixedStepsPerFrame;

        public static SN.Vector3 Gravity { get; set; } = new(0, -9.81f, 0);

        /// <summary>
        /// When true, dynamic rigidbodies that touch no collider stop at world Y = 0 (or the terrain height there).
        /// On by default for existing projects; turn it off for space / void scenes.
        /// </summary>
        public static bool FallbackGroundPlane { get; set; } = true;

        /// <summary>Bodies slower than these (m/s, deg/s) for <see cref="SleepTime"/> seconds fall asleep.</summary>
        public static float SleepLinearThreshold { get; set; } = 0.05f;
        public static float SleepAngularThreshold { get; set; } = 2f;
        public static float SleepTime { get; set; } = 0.5f;

        static string? _loadedFrom;
        static DateTime _loadedStamp;

        public static void ResetToDefaults()
        {
            FixedTimestep = Time.DefaultFixedDeltaTime;
            MaximumDeltaTime = Time.DefaultMaximumDeltaTime;
            MaximumFixedStepsPerFrame = Time.DefaultMaximumFixedStepsPerFrame;
            Gravity = new SN.Vector3(0, -9.81f, 0);
            FallbackGroundPlane = true;
            SleepLinearThreshold = 0.05f;
            SleepAngularThreshold = 2f;
            SleepTime = 0.5f;
            _loadedFrom = null;
        }

        /// <summary>Reload the project file when it changed, then push the values into <see cref="Time"/> and <see cref="Physics.Gravity"/>.</summary>
        public static void ApplyForPlay()
        {
            TryLoadFromProject();
            Time.ConfigureProjectDefaults(FixedTimestep, MaximumDeltaTime, MaximumFixedStepsPerFrame);
            Physics.Gravity = Gravity;
        }

        public static string? GetSettingsPathForCurrentProject(bool create = false)
        {
            var proj = ProjectService.Current;
            if (proj == null || string.IsNullOrWhiteSpace(proj.RootPath)) return null;
            var dir = Path.Combine(proj.RootPath, "ProjectSettings");
            if (create) Directory.CreateDirectory(dir);
            return Path.Combine(dir, SettingsFileName);
        }

        public static bool TryLoadFromProject()
        {
            var path = GetSettingsPathForCurrentProject();
            if (path == null || !File.Exists(path))
            {
                if (_loadedFrom != null) ResetToDefaults();
                return false;
            }
            try
            {
                var stamp = File.GetLastWriteTimeUtc(path);
                if (string.Equals(_loadedFrom, path, StringComparison.OrdinalIgnoreCase) && stamp == _loadedStamp)
                    return true;
                var dto = JsonSerializer.Deserialize<PhysicsSettingsDto>(File.ReadAllText(path));
                if (dto == null) return false;
                ResetToDefaults();
                if (dto.FixedTimestep > 0) FixedTimestep = dto.FixedTimestep;
                if (dto.MaximumDeltaTime > 0) MaximumDeltaTime = dto.MaximumDeltaTime;
                if (dto.MaximumFixedStepsPerFrame > 0) MaximumFixedStepsPerFrame = dto.MaximumFixedStepsPerFrame;
                if (dto.Gravity is { Length: 3 } g) Gravity = new SN.Vector3(g[0], g[1], g[2]);
                if (dto.FallbackGroundPlane.HasValue) FallbackGroundPlane = dto.FallbackGroundPlane.Value;
                if (dto.SleepLinearThreshold >= 0) SleepLinearThreshold = dto.SleepLinearThreshold;
                if (dto.SleepAngularThreshold >= 0) SleepAngularThreshold = dto.SleepAngularThreshold;
                if (dto.SleepTime > 0) SleepTime = dto.SleepTime;
                _loadedFrom = path;
                _loadedStamp = stamp;
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning($"[PhysicsSettings] Failed to load: {ex.Message}");
                return false;
            }
        }

        public static bool TrySaveToProject()
        {
            var path = GetSettingsPathForCurrentProject(create: true);
            if (path == null) return false;
            try
            {
                var dto = new PhysicsSettingsDto
                {
                    FixedTimestep = FixedTimestep,
                    MaximumDeltaTime = MaximumDeltaTime,
                    MaximumFixedStepsPerFrame = MaximumFixedStepsPerFrame,
                    Gravity = new[] { Gravity.X, Gravity.Y, Gravity.Z },
                    FallbackGroundPlane = FallbackGroundPlane,
                    SleepLinearThreshold = SleepLinearThreshold,
                    SleepAngularThreshold = SleepAngularThreshold,
                    SleepTime = SleepTime,
                };
                File.WriteAllText(path, JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true }));
                _loadedFrom = path;
                _loadedStamp = File.GetLastWriteTimeUtc(path);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning($"[PhysicsSettings] Failed to save: {ex.Message}");
                return false;
            }
        }

        sealed class PhysicsSettingsDto
        {
            [JsonPropertyName("version")] public int Version { get; set; } = 1;
            [JsonPropertyName("fixedTimestep")] public float FixedTimestep { get; set; }
            [JsonPropertyName("maximumDeltaTime")] public float MaximumDeltaTime { get; set; }
            [JsonPropertyName("maximumFixedStepsPerFrame")] public int MaximumFixedStepsPerFrame { get; set; }
            [JsonPropertyName("gravity")] public float[]? Gravity { get; set; }
            [JsonPropertyName("fallbackGroundPlane")] public bool? FallbackGroundPlane { get; set; }
            [JsonPropertyName("sleepLinearThreshold")] public float SleepLinearThreshold { get; set; } = -1;
            [JsonPropertyName("sleepAngularThreshold")] public float SleepAngularThreshold { get; set; } = -1;
            [JsonPropertyName("sleepTime")] public float SleepTime { get; set; }
        }
    }
}
