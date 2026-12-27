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

    /// <summary>
    /// Seed rendering.json for a brand-new project: Medium quality in <see cref="RenderColorSpace.Linear"/>, with the
    /// recommended Android and Xbox tiers. Existing projects never pass through here, so a missing <c>colorSpace</c>
    /// key still loads as Gamma and a missing <c>platforms</c> block keeps one tier for every platform.
    /// </summary>
    public static bool WriteNewProjectDefaults(Project? project)
    {
        var path = PathFor(project);
        if (path == null || File.Exists(path)) return false;
        var quality = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
        quality.ColorSpace = RenderColorSpace.Linear;
        quality.ApplyModernDefaults();
        quality.SetOverride(QualityPlatform.Android, ProjectQualitySettings.CreatePlatformDefaults(QualityPlatform.Android, quality));
        quality.SetOverride(QualityPlatform.Xbox, ProjectQualitySettings.CreatePlatformDefaults(QualityPlatform.Xbox, quality));
        return WriteMerged(project, root =>
        {
            root["useDeferredRendering"] = true;
            root["quality"] = WriteQuality(quality);
        });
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

    /// <summary>
    /// Read the <c>quality</c> block. Missing keys keep the Medium preset / pre-tier defaults, and a missing
    /// <c>platforms</c> object means every platform uses the base values (the behaviour before tiers existed).
    /// </summary>
    internal static ProjectQualitySettings ReadQuality(JsonElement q)
        => ReadQuality(q, ProjectQualitySettings.CreatePreset(QualityLevel.Medium), allowPlatforms: true);

    /// <summary>A platform tier inherits every key it does not set from <paramref name="template"/> (the base settings).</summary>
    static ProjectQualitySettings ReadQuality(JsonElement q, ProjectQualitySettings template, bool allowPlatforms)
    {
        var s = template.Clone();
        foreach (var p in Enum.GetValues<QualityPlatform>()) s.SetOverride(p, null);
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
        if (allowPlatforms && q.TryGetProperty("colorSpace", out var cs) && cs.ValueKind == JsonValueKind.String
            && Enum.TryParse<RenderColorSpace>(cs.GetString(), ignoreCase: true, out var colorSpace))
            s.ColorSpace = colorSpace;

        if (q.TryGetProperty("msaa", out var msaa) && msaa.TryGetInt32(out int samples)) s.MsaaSamples = samples;
        if (q.TryGetProperty("shadowDistance", out var sd) && sd.TryGetDouble(out double dist)) s.ShadowDistance = (float)dist;
        if (q.TryGetProperty("maxTextureSize", out var mts) && mts.TryGetInt32(out int maxTex)) s.MaxTextureSize = maxTex;
        if (q.TryGetProperty("textureMipLimit", out var tml) && tml.TryGetInt32(out int mipLimit)) s.TextureMipLimit = mipLimit;
        if (q.TryGetProperty("lodBias", out var lb) && lb.TryGetDouble(out double lodBias)) s.LodBias = (float)lodBias;
        if (q.TryGetProperty("maxLightsPerObject", out var ml) && ml.TryGetInt32(out int lights)) s.MaxLightsPerObject = lights;
        if (q.TryGetProperty("maxShadowedSpotLights", out var ms) && ms.TryGetInt32(out int spots)) s.MaxShadowedSpotLights = spots;
        if (q.TryGetProperty("maxShadowedPointLights", out var mp) && mp.TryGetInt32(out int points)) s.MaxShadowedPointLights = points;
        if (q.TryGetProperty("ssao", out var ao) && ao.ValueKind == JsonValueKind.String
            && Enum.TryParse<SsaoQuality>(ao.GetString(), ignoreCase: true, out var ssao))
            s.Ssao = ssao;
        if (TryBool(q, "ssr", out bool ssr)) s.AllowSsr = ssr;
        if (TryBool(q, "bloom", out bool bloom)) s.AllowBloom = bloom;
        if (TryBool(q, "volumetricFog", out bool volFog)) s.AllowVolumetricFog = volFog;
        if (q.TryGetProperty("volumetricFogMaxSteps", out var vs2) && vs2.TryGetInt32(out int steps)) s.VolumetricFogMaxSteps = steps;
        if (q.TryGetProperty("fogLocalLights", out var fl) && fl.TryGetInt32(out int fogLights)) s.VolumetricFogLocalLights = fogLights;
        if (TryBool(q, "taa", out bool taa)) s.AllowTaa = taa;
        if (TryBool(q, "postProcessing", out bool post)) s.AllowPostProcessing = post;
        if (TryBool(q, "motionBlur", out bool motionBlur)) s.AllowMotionBlur = motionBlur;
        if (TryBool(q, "sunShafts", out bool sunShafts)) s.AllowSunShafts = sunShafts;
        if (TryBool(q, "defaultPostEffects", out bool defaultPost)) s.DefaultPostEffects = defaultPost;
        if (TryEnum(q, "taaMode", out TaaMode taaMode)) s.TemporalAA = taaMode;
        if (TryBool(q, "taaForward", out bool taaForward)) s.TaaForwardPath = taaForward;
        if (TryBool(q, "taaPlanets", out bool taaPlanets)) s.TaaOnPlanets = taaPlanets;
        if (TryBool(q, "motionVectorOverlays", out bool mvOverlays)) s.MotionVectorOverlays = mvOverlays;
        if (TryEnum(q, "aoMethod", out AmbientOcclusionMethod aoMethod)) s.AoMethod = aoMethod;
        if (TryEnum(q, "ssrMode", out SsrMode ssrMode)) s.SsrMode = ssrMode;
        if (TryEnum(q, "upscaler", out UpscaleFilter upscaler)) s.Upscaler = upscaler;
        if (q.TryGetProperty("fsrSharpness", out var fs) && fs.TryGetDouble(out double sharp)) s.FsrSharpness = (float)sharp;
        if (TryBool(q, "dynamicResolution", out bool dynRes)) s.DynamicResolution = dynRes;
        if (q.TryGetProperty("dynResMinScale", out var dmin) && dmin.TryGetDouble(out double dynMin)) s.DynamicResolutionMinScale = (float)dynMin;
        if (q.TryGetProperty("dynResMaxScale", out var dmax) && dmax.TryGetDouble(out double dynMax)) s.DynamicResolutionMaxScale = (float)dynMax;
        if (q.TryGetProperty("dynResTargetMs", out var dms) && dms.TryGetDouble(out double dynMs)) s.DynamicResolutionTargetMs = (float)dynMs;
        if (TryBool(q, "clusteredLighting", out bool clustered)) s.ClusteredLighting = clustered;
        if (q.TryGetProperty("maxVisibleLights", out var mvl) && mvl.TryGetInt32(out int visLights)) s.MaxVisibleLights = visLights;
        if (q.TryGetProperty("maxLightsPerCluster", out var mlc) && mlc.TryGetInt32(out int clusterLights)) s.MaxLightsPerCluster = clusterLights;
        if (TryBool(q, "dynamicShadowResolution", out bool dynShadow)) s.DynamicShadowResolution = dynShadow;
        if (TryBool(q, "cacheStaticShadows", out bool cacheShadows)) s.CacheStaticShadows = cacheShadows;
        if (TryBool(q, "gbufferDecals", out bool gbufferDecals)) s.GBufferDecals = gbufferDecals;

        if (allowPlatforms && q.TryGetProperty("platforms", out var platforms) && platforms.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in platforms.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object
                    || !Enum.TryParse<QualityPlatform>(prop.Name, ignoreCase: true, out var platform))
                    continue;
                s.SetOverride(platform, ReadQuality(prop.Value, s, allowPlatforms: false));
            }
        }
        s.Normalize();
        return s;
    }

    static bool TryBool(JsonElement q, string key, out bool value)
    {
        value = false;
        if (!q.TryGetProperty(key, out var e) || e.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = e.GetBoolean();
        return true;
    }

    static bool TryEnum<T>(JsonElement q, string key, out T value) where T : struct, Enum
    {
        value = default;
        return q.TryGetProperty(key, out var e) && e.ValueKind == JsonValueKind.String
               && Enum.TryParse(e.GetString(), ignoreCase: true, out value) && Enum.IsDefined(value);
    }

    internal static JsonObject WriteQuality(ProjectQualitySettings s)
    {
        var o = WriteTier(s);
        o["colorSpace"] = s.ColorSpace.ToString();
        JsonObject? platforms = null;
        foreach (var p in Enum.GetValues<QualityPlatform>())
        {
            var tier = s.GetOverride(p);
            if (tier == null) continue;
            (platforms ??= new JsonObject())[p.ToString().ToLowerInvariant()] = WriteTier(tier);
        }
        if (platforms != null) o["platforms"] = platforms;
        return o;
    }

    static JsonObject WriteTier(ProjectQualitySettings s) => new()
    {
        ["level"] = s.Level.ToString(),
        ["shadowsEnabled"] = s.ShadowsEnabled,
        ["shadowResolutionCap"] = s.ShadowResolutionCap,
        ["maxCascades"] = s.MaxCascades,
        ["renderScale"] = Math.Round(s.RenderScale, 3),
        ["vSync"] = s.VSync,
        ["targetFrameRate"] = s.TargetFrameRate,
        ["msaa"] = s.MsaaSamples,
        ["shadowDistance"] = Math.Round(s.ShadowDistance, 2),
        ["maxTextureSize"] = s.MaxTextureSize,
        ["textureMipLimit"] = s.TextureMipLimit,
        ["lodBias"] = Math.Round(s.LodBias, 3),
        ["maxLightsPerObject"] = s.MaxLightsPerObject,
        ["maxShadowedSpotLights"] = s.MaxShadowedSpotLights,
        ["maxShadowedPointLights"] = s.MaxShadowedPointLights,
        ["ssao"] = s.Ssao.ToString(),
        ["ssr"] = s.AllowSsr,
        ["bloom"] = s.AllowBloom,
        ["volumetricFog"] = s.AllowVolumetricFog,
        ["volumetricFogMaxSteps"] = s.VolumetricFogMaxSteps,
        ["fogLocalLights"] = s.VolumetricFogLocalLights,
        ["taa"] = s.AllowTaa,
        ["postProcessing"] = s.AllowPostProcessing,
        ["motionBlur"] = s.AllowMotionBlur,
        ["sunShafts"] = s.AllowSunShafts,
        ["defaultPostEffects"] = s.DefaultPostEffects,
        ["taaMode"] = s.TemporalAA.ToString(),
        ["taaForward"] = s.TaaForwardPath,
        ["taaPlanets"] = s.TaaOnPlanets,
        ["motionVectorOverlays"] = s.MotionVectorOverlays,
        ["aoMethod"] = s.AoMethod.ToString(),
        ["ssrMode"] = s.SsrMode.ToString(),
        ["upscaler"] = s.Upscaler.ToString(),
        ["fsrSharpness"] = Math.Round(s.FsrSharpness, 3),
        ["dynamicResolution"] = s.DynamicResolution,
        ["dynResMinScale"] = Math.Round(s.DynamicResolutionMinScale, 3),
        ["dynResMaxScale"] = Math.Round(s.DynamicResolutionMaxScale, 3),
        ["dynResTargetMs"] = Math.Round(s.DynamicResolutionTargetMs, 2),
        ["clusteredLighting"] = s.ClusteredLighting,
        ["maxVisibleLights"] = s.MaxVisibleLights,
        ["maxLightsPerCluster"] = s.MaxLightsPerCluster,
        ["dynamicShadowResolution"] = s.DynamicShadowResolution,
        ["cacheStaticShadows"] = s.CacheStaticShadows,
        ["gbufferDecals"] = s.GBufferDecals,
    };
}
