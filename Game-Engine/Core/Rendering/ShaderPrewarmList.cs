#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering.GPU;

namespace Game_Engine.Core.Rendering;

/// <summary>Scene content that selects lazily compiled programs. <see cref="Known"/> false = no scene to inspect.</summary>
public readonly record struct ScenePrewarmFeatures(
    bool Known,
    bool Terrain = false,
    bool Planets = false,
    bool Decals = false,
    bool HalfResParticles = false,
    bool Taa = false,
    bool Ssao = false,
    bool Ssr = false,
    bool MatUntextured = false,
    bool MatAlbedo = false,
    bool MatMaps = false)
{
    public static ScenePrewarmFeatures Unknown => new(false);

    /// <summary>Walks the hierarchy once (disabled objects included: they may be enabled during play).</summary>
    public static ScenePrewarmFeatures Scan(IEnumerable<GameObject>? roots)
    {
        if (roots == null) return Unknown;
        var acc = new Accumulator();
        foreach (var go in roots) Visit(go, ref acc);
        return acc.Any ? new ScenePrewarmFeatures(true, acc.Terrain, acc.Planets, acc.Decals, acc.HalfRes, acc.Taa, acc.Ssao, acc.Ssr,
            acc.MatUntextured, acc.MatAlbedo, acc.MatMaps) : Unknown;
    }

    struct Accumulator
    {
        public bool Any, Terrain, Planets, Decals, HalfRes, Taa, Ssao, Ssr;
        public bool MatUntextured, MatAlbedo, MatMaps;
    }

    static void Visit(GameObject go, ref Accumulator acc)
    {
        acc.Any = true;
        var behaviors = go.Behaviors;
        for (int i = 0; i < behaviors.Count; i++)
        {
            switch (behaviors[i])
            {
                case Game_Engine.Core.Component.Terrain: acc.Terrain = true; break;
                case PlanetTerrain: acc.Planets = true; break;
                case Decal: acc.Decals = true; break;
                case ParticleEmitter { HalfResolution: true }: acc.HalfRes = true; break;
                case PostProcessVolume v:
                    acc.Taa |= v.TAAEnabled;
                    acc.Ssao |= v.SSAOEnabled;
                    acc.Ssr |= v.SSREnabled;
                    break;
                case MeshRenderer mr:
                    NoteMaterial(mr.Material, ref acc);
                    if (mr.ResolvedMaterials != null)
                    {
                        for (int m = 0; m < mr.ResolvedMaterials.Count; m++)
                            NoteMaterial(mr.ResolvedMaterials[m], ref acc);
                    }
                    break;
            }
        }
        var children = go.Children;
        for (int i = 0; i < children.Count; i++) Visit(children[i], ref acc);
    }

    static void NoteMaterial(Material? mat, ref Accumulator acc)
    {
        if (mat == null || !string.IsNullOrWhiteSpace(mat.ShaderAssetPath)) return;
        switch (StandardMaterialMath.Classify(mat))
        {
            case StandardMaterialKind.Untextured: acc.MatUntextured = true; break;
            case StandardMaterialKind.AlbedoOnly: acc.MatAlbedo = true; break;
            default: acc.MatMaps = true; break;
        }
    }
}

/// <summary>
/// GL-free choice of built-in programs to prewarm after load: the variants the renderer otherwise compiles on first
/// use (motion-vector TAA, GTAO, Hi-Z SSR, FSR, G-buffer decals, terrain/planet G-buffer, forward velocity, particle
/// composite, planet grass, IBL filter). Scene features narrow the set; an unknown scene gets the quality-driven set.
/// Keys must match the ones <see cref="ViewRenderResources"/> and the passes request.
/// </summary>
public static class ShaderPrewarmList
{
    static readonly ShaderVariantKey s_ssrComposite = ShaderVariantKey.Of(("SSR_COMPOSITE", null));
    static readonly ShaderVariantKey s_decalNormal = ShaderVariantKey.Of(("DECAL_NORMAL_PASS", null));
    static readonly ShaderVariantKey s_planetGBuffer = ShaderVariantKey.Of(("GBUFFER_PASS", null));

    /// <param name="deferred">The view renders deferred (<see cref="GameRenderPipeline.UseDeferred(ViewRenderResources?)"/>).</param>
    /// <param name="terrainVariant">Base terrain variant of the view (merged with <c>GBUFFER_PASS</c>).</param>
    public static List<ShaderPrewarmRequest> Build(ProjectQualitySettings q, bool deferred, ScenePrewarmFeatures scene,
        ShaderVariantKey? terrainVariant = null)
    {
        var list = new List<ShaderPrewarmRequest>(24);
        const string fs = ShaderSources.Paths.FullscreenVert;
        bool known = scene.Known;
        bool post = q.AllowPostProcessing;

        bool taa = post && q.AllowTaa && q.TemporalAA == TaaMode.MotionVectors && (!known || scene.Taa);
        if (taa)
        {
            list.Add(new(fs, ShaderSources.Paths.TaaResolveMVFrag));
            if (deferred)
                list.Add(new(ShaderSources.Paths.GBufferVert, ShaderSources.Paths.GBufferFrag, ViewRenderResources.MotionVectorsVariant));
            if (deferred ? q.MotionVectorOverlays : q.TaaForwardPath)
                list.Add(new(ShaderSources.Paths.StandardVert, ShaderSources.Paths.ForwardVelocityFrag, ViewRenderResources.MotionVectorsVariant));
            if (q.MotionVectorOverlays && (deferred || q.TaaForwardPath))
            {
                var mv = ViewRenderResources.MotionVectorsVariant;
                var cutout = ShaderVariantKey.Of(("MOTION_VECTORS", null), ("OVERLAY_CUTOUT", null));
                list.Add(new(ShaderSources.Paths.PlanetGpuGrassVert, ShaderSources.Paths.OverlayVelocityFrag, cutout));
                list.Add(new(ShaderSources.Paths.PlanetForestCanopyVert, ShaderSources.Paths.OverlayVelocityFrag, mv));
                list.Add(new(ShaderSources.Paths.PlanetWaterVert, ShaderSources.Paths.OverlayVelocityFrag, mv));
                list.Add(new(ShaderSources.Paths.WaterVert, ShaderSources.Paths.OverlayVelocityFrag, mv));
                list.Add(new(ShaderSources.Paths.PlanetCloudsVert, ShaderSources.Paths.PlanetCloudsVelocityFrag));
                list.Add(new(ShaderSources.Paths.PlanetAtmosphereVert, ShaderSources.Paths.ReactiveVelocityFrag));
            }
        }

        if (deferred)
        {
            if (post && q.Ssao != SsaoQuality.Off && q.AoMethod == AmbientOcclusionMethod.Gtao && (!known || scene.Ssao))
            {
                list.Add(new(fs, ShaderSources.Paths.GtaoFrag));
                list.Add(new(fs, ShaderSources.Paths.GtaoTemporalFrag));
            }
            if (post && q.AllowSsr && q.SsrMode == SsrMode.HiZ && (!known || scene.Ssr))
            {
                list.Add(new(fs, ShaderSources.Paths.HiZFrag));
                list.Add(new(fs, ShaderSources.Paths.SSRHiZFrag));
                list.Add(new(fs, ShaderSources.Paths.SSRResolveFrag));
                list.Add(new(fs, ShaderSources.Paths.SSRResolveFrag, s_ssrComposite));
            }
            if (q.GBufferDecals && (!known || scene.Decals))
            {
                list.Add(new(ShaderSources.Paths.DecalVert, ShaderSources.Paths.DecalGBufferFrag));
                list.Add(new(ShaderSources.Paths.DecalVert, ShaderSources.Paths.DecalGBufferFrag, s_decalNormal));
            }
            if (!known || scene.Terrain)
                list.Add(new(ShaderSources.Paths.TerrainVert, ShaderSources.Paths.TerrainFrag,
                    ViewRenderResources.TerrainGBufferVariant(terrainVariant ?? ShaderVariantKey.Empty)));
            if (scene.Planets)
                list.Add(new(ShaderSources.Paths.PlanetTerrainVert, ShaderSources.Paths.PlanetTerrainFrag, s_planetGBuffer));
        }

        bool xboxInternalScale = ProjectQualitySettings.RuntimePlatform == QualityPlatform.Xbox;
        if (q.Upscaler == UpscaleFilter.Fsr1 && (q.RenderScale < 0.999f || q.DynamicResolution || xboxInternalScale))
        {
            list.Add(new(fs, ShaderSources.Paths.FsrEasuFrag));
            list.Add(new(fs, ShaderSources.Paths.FsrRcasFrag));
        }

        if (scene.HalfResParticles)
            list.Add(new(fs, SceneEffectTargets.ParticleCompositeFrag));
        if (scene.Planets)
            list.Add(new(ShaderSources.Paths.PlanetGpuGrassVert, ShaderSources.Paths.PlanetGpuGrassFrag));
        list.Add(new(fs, EnvironmentLighting.FilterFragPath));
        AddStandardMaterialVariants(list, deferred, scene, q);
        return list;
    }

    /// <summary>
    /// Specialized Standard / G-buffer programs the scene can draw. Unknown scenes get the three
    /// material kinds; a scanned scene only queues kinds its materials actually use.
    /// The un-keyworded full program is compiled at view startup and remains the fallback.
    /// </summary>
    public static void AddStandardMaterialVariants(
        List<ShaderPrewarmRequest> list,
        bool deferred,
        ScenePrewarmFeatures scene,
        ProjectQualitySettings q)
    {
        bool mv = q.AllowPostProcessing && q.AllowTaa && q.TemporalAA == TaaMode.MotionVectors;
        void AddKind(StandardMaterialKind kind)
        {
            var key = StandardMaterialMath.VariantKey(kind, motionVectors: false);
            list.Add(new(ShaderSources.Paths.StandardVert, ShaderSources.Paths.StandardFrag, ShadowSampling.WithFilter(key, ShadowSampling.ModeHard)));
            list.Add(new(ShaderSources.Paths.StandardVert, ShaderSources.Paths.StandardFrag, ShadowSampling.WithFilter(key, ShadowSampling.ModePcf)));
            list.Add(new(ShaderSources.Paths.StandardVert, ShaderSources.Paths.StandardFrag, ShadowSampling.WithFilter(key, ShadowSampling.ModeSoft)));
            if (deferred)
            {
                list.Add(new(ShaderSources.Paths.GBufferVert, ShaderSources.Paths.GBufferFrag, key));
                if (mv)
                    list.Add(new(ShaderSources.Paths.GBufferVert, ShaderSources.Paths.GBufferFrag,
                        StandardMaterialMath.VariantKey(kind, motionVectors: true)));
            }
            if (mv && (!deferred || q.TaaForwardPath))
                list.Add(new(ShaderSources.Paths.StandardVert, ShaderSources.Paths.ForwardVelocityFrag,
                    StandardMaterialMath.VariantKey(kind, motionVectors: true)));
        }

        if (!scene.Known)
        {
            AddKind(StandardMaterialKind.Untextured);
            AddKind(StandardMaterialKind.AlbedoOnly);
            AddKind(StandardMaterialKind.FullMaps);
            return;
        }
        if (scene.MatUntextured) AddKind(StandardMaterialKind.Untextured);
        if (scene.MatAlbedo) AddKind(StandardMaterialKind.AlbedoOnly);
        if (scene.MatMaps) AddKind(StandardMaterialKind.FullMaps);
    }

    /// <summary>
    /// Custom <c>.shader</c> programs the current scene can draw. Forward is always queued;
    /// GBuffer when the view is deferred; ShadowCaster for every custom shader in the scene
    /// (the pass is cheap to skip later if the file has no caster). Unused keyword variants are not listed.
    /// </summary>
    public static List<CustomShaderPrewarmRequest> CollectCustomShaders(IEnumerable<GameObject>? roots, bool deferred)
    {
        var list = new List<CustomShaderPrewarmRequest>();
        if (roots == null) return list;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var go in roots) CollectCustomVisit(go, deferred, seen, list);
        return list;
    }

    static void CollectCustomVisit(GameObject go, bool deferred, HashSet<string> seen, List<CustomShaderPrewarmRequest> list)
    {
        var behaviors = go.Behaviors;
        for (int i = 0; i < behaviors.Count; i++)
        {
            if (behaviors[i] is not MeshRenderer mr) continue;
            QueueCustom(mr.Material, deferred, seen, list);
            var resolved = mr.ResolvedMaterials;
            if (resolved == null) continue;
            for (int m = 0; m < resolved.Count; m++)
                QueueCustom(resolved[m], deferred, seen, list);
        }
        var children = go.Children;
        for (int i = 0; i < children.Count; i++)
            CollectCustomVisit(children[i], deferred, seen, list);
    }

    static void QueueCustom(Material? mat, bool deferred, HashSet<string> seen, List<CustomShaderPrewarmRequest> list)
    {
        if (mat == null || string.IsNullOrWhiteSpace(mat.ShaderAssetPath)) return;
        string? abs = ResolveShaderPath(mat.ShaderAssetPath);
        if (string.IsNullOrWhiteSpace(abs) || !seen.Add(abs)) return;
        list.Add(new(abs, ShaderPassType.Forward));
        if (deferred) list.Add(new(abs, ShaderPassType.GBuffer));
        list.Add(new(abs, ShaderPassType.ShadowCaster));
    }

    static string? ResolveShaderPath(string shaderPath)
    {
        try
        {
            if (System.IO.Path.IsPathRooted(shaderPath))
            {
                var abs = System.IO.Path.GetFullPath(shaderPath);
                return System.IO.File.Exists(abs) ? abs : (AssetPathRemap.FindExisting(shaderPath) ?? abs);
            }
            var proj = ProjectService.Current;
            if (proj != null)
            {
                var abs = System.IO.Path.GetFullPath(System.IO.Path.Combine(proj.RootPath, shaderPath));
                if (System.IO.File.Exists(abs)) return abs;
            }
            return AssetPathRemap.FindExisting(shaderPath) ?? shaderPath;
        }
        catch { return shaderPath; }
    }
}
