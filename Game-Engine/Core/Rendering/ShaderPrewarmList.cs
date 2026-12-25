#nullable enable
using System;
using System.Collections.Generic;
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
    bool Ssr = false)
{
    public static ScenePrewarmFeatures Unknown => new(false);

    /// <summary>Walks the hierarchy once (disabled objects included: they may be enabled during play).</summary>
    public static ScenePrewarmFeatures Scan(IEnumerable<GameObject>? roots)
    {
        if (roots == null) return Unknown;
        var acc = new Accumulator();
        foreach (var go in roots) Visit(go, ref acc);
        return acc.Any ? new ScenePrewarmFeatures(true, acc.Terrain, acc.Planets, acc.Decals, acc.HalfRes, acc.Taa, acc.Ssao, acc.Ssr) : Unknown;
    }

    struct Accumulator
    {
        public bool Any, Terrain, Planets, Decals, HalfRes, Taa, Ssao, Ssr;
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
            }
        }
        var children = go.Children;
        for (int i = 0; i < children.Count; i++) Visit(children[i], ref acc);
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
        return list;
    }
}
