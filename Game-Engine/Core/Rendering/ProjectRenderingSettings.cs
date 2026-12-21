#nullable enable
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Game_Engine.Core;

namespace Game_Engine.Core.Rendering;

/// <summary>
/// Persisted per-project rendering options (separate from build.json). The file also carries the
/// <c>quality</c> block for <see cref="ProjectQualitySettings"/>; the build copies it into the player data.
/// </summary>
public static class ProjectRenderingSettings
{
    /// <summary>When true, <see cref="Game_Engine.Views.GameView"/> uses the deferred path in play mode.</summary>
    public static bool UseDeferredRendering { get; private set; } = true;

    public static string? PathFor(Project? p) =>
        p == null ? null : System.IO.Path.Combine(p.RootPath, "ProjectSettings", "rendering.json");

    public static void Load(Project? project)
    {
        UseDeferredRendering = true;
        var quality = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
        var path = PathFor(project);
        if (path != null && File.Exists(path))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("useDeferredRendering", out var d))
                    UseDeferredRendering = d.GetBoolean();
                if (doc.RootElement.TryGetProperty("quality", out var q) && q.ValueKind == JsonValueKind.Object)
                    quality = ReadQuality(q);
            }
            catch
            {
                /* keep defaults */
            }
        }
        ProjectQualitySettings.SetCurrent(quality);
    }

    public static void Save(Project? project, bool useDeferred)
    {
        if (WriteMerged(project, root => root["useDeferredRendering"] = useDeferred))
            UseDeferredRendering = useDeferred;
    }

    /// <summary>Write the quality block (keeping the other keys) and make it the active settings.</summary>
    public static bool SaveQuality(Project? project, ProjectQualitySettings quality)
    {
        var copy = quality.Clone();
        copy.Normalize();
        bool ok = WriteMerged(project, root => root["quality"] = WriteQuality(copy));
        ProjectQualitySettings.SetCurrent(copy);
        return ok;
    }

    static bool WriteMerged(Project? project, Action<JsonObject> edit)
    {
        var path = PathFor(project);
        if (path == null) return false;
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            JsonObject root;
            try
            {
                root = File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject o ? o : new JsonObject();
            }
            catch
            {
                root = new JsonObject();
            }
            if (!root.ContainsKey("useDeferredRendering"))
                root["useDeferredRendering"] = UseDeferredRendering;
            edit(root);
            File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static ProjectQualitySettings ReadQuality(JsonElement q)
    {
        var s = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
        if (q.TryGetProperty("level", out var lv) && lv.ValueKind == JsonValueKind.String
            && Enum.TryParse<QualityLevel>(lv.GetString(), ignoreCase: true, out var level))
            s.Level = level;
        if (q.TryGetProperty("shadowsEnabled", out var se) && se.ValueKind is JsonValueKind.True or JsonValueKind.False)
            s.ShadowsEnabled = se.GetBoolean();
        if (q.TryGetProperty("shadowResolutionCap", out var sr) && sr.TryGetInt32(out int res))
            s.ShadowResolutionCap = res;
        if (q.TryGetProperty("maxCascades", out var mc) && mc.TryGetInt32(out int cascades))
            s.MaxCascades = cascades;
        if (q.TryGetProperty("renderScale", out var rs) && rs.TryGetDouble(out double scale))
            s.RenderScale = (float)scale;
        if (q.TryGetProperty("vSync", out var vs) && vs.ValueKind is JsonValueKind.True or JsonValueKind.False)
            s.VSync = vs.GetBoolean();
        if (q.TryGetProperty("targetFrameRate", out var tf) && tf.TryGetInt32(out int fps))
            s.TargetFrameRate = fps;
        s.Normalize();
        return s;
    }

    internal static JsonObject WriteQuality(ProjectQualitySettings s) => new()
    {
        ["level"] = s.Level.ToString(),
        ["shadowsEnabled"] = s.ShadowsEnabled,
        ["shadowResolutionCap"] = s.ShadowResolutionCap,
        ["maxCascades"] = s.MaxCascades,
        ["renderScale"] = Math.Round(s.RenderScale, 3),
        ["vSync"] = s.VSync,
        ["targetFrameRate"] = s.TargetFrameRate,
    };
}
