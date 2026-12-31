using System;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Noise;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

public static class PlanetWaterSampler
{
    public const int MaxWaterBodies = 8;
    public const int MaxWaterPaths = 8;
    static readonly string[] s_beachOnly = { "Beach" };

    public static (float min, float max) GetTerrainRange(PlanetConfig config)
    {
        float maxAmp = 0f;
        if (config.Biomes != null)
        {
            foreach (var b in config.Biomes)
                maxAmp = MathF.Max(maxAmp, b.HeightAmplitude);
        }
        return (config.Radius - maxAmp, config.Radius + maxAmp);
    }

    /// <summary>
    /// Coastal / basin band for water fill. Upper bound stays near Radius so
    /// fillFraction cannot climb mid-elevation hills (mountain amp must not apply).
    /// </summary>
    public static (float min, float max) GetOceanTerrainRange(PlanetConfig config)
    {
        float amp = 5f;
        if (config.Biomes != null)
        {
            for (int i = 0; i < config.Biomes.Length; i++)
            {
                var b = config.Biomes[i];
                if (b.SpawnWater || (b.MinAltitude <= 0.12f && b.HeightAmplitude <= 12f))
                    amp = MathF.Max(amp, MathF.Min(b.HeightAmplitude, 12f));
            }
        }
        // High end at Radius: fillFraction 0.55 sits near the basin lip so the
        // water sheet can stretch to the ocean cutout walls (not stop meters inland).
        return (config.Radius - amp, config.Radius + 1.25f);
    }

    public static float FillRadius(PlanetConfig config, float fillFraction)
    {
        var (min, max) = GetTerrainRange(config);
        return min + Math.Clamp(fillFraction, 0f, 1f) * (max - min);
    }

    public static float FillOceanRadius(PlanetConfig config, float fillFraction)
    {
        var (min, max) = GetOceanTerrainRange(config);
        return min + Math.Clamp(fillFraction, 0f, 1f) * (max - min);
    }

    public static bool UsesMultiLevelWater(PlanetConfig config)
        => config.WaterBodies is { Length: > 0 };

    static bool HasOceanBody(PlanetConfig config)
    {
        var bodies = config.WaterBodies;
        if (bodies is not { Length: > 0 })
            return false;
        for (int i = 0; i < bodies.Length; i++)
            if (bodies[i].Kind == PlanetWaterBodyKind.Ocean)
                return true;
        return false;
    }

    static bool IsBelowOcean(PlanetConfig config, float terrainRadius, float margin = 0f)
        => HasOceanBody(config)
           && terrainRadius <= GetOceanFillRadius(config) + margin;

    public static float GetOceanFillRadius(PlanetConfig config)
    {
        float fillFraction = 0.55f;
        var bodies = config.WaterBodies;
        if (bodies != null)
        {
            for (int i = 0; i < bodies.Length; i++)
            {
                if (bodies[i].Kind == PlanetWaterBodyKind.Ocean)
                {
                    fillFraction = bodies[i].FillFraction;
                    break;
                }
            }
        }

        float amp = 5f;
        if (config.Biomes != null)
        {
            for (int i = 0; i < config.Biomes.Length; i++)
            {
                var b = config.Biomes[i];
                if (b.SpawnWater)
                    amp = MathF.Max(amp, MathF.Min(b.HeightAmplitude, 10f));
            }
        }

        // 0.5 = Radius. Small nudge only — one constant sphere for the whole planet.
        float t = Math.Clamp(fillFraction, 0f, 1f);
        return config.Radius + (t - 0.5f) * MathF.Max(4f, amp * 0.75f);
    }

    public static float ResolveSeaLevel(PlanetConfig config, float seaLevelFraction)
    {
        if (UsesMultiLevelWater(config))
            return GetOceanFillRadius(config);

        return FillOceanRadius(config, seaLevelFraction);
    }

    /// <summary>
    /// Smooth signed scalar field whose zero-level contour (<c>0</c>) is the river/stream center line.
    /// Differentiating this signed field (rather than the folded <c>|field|</c> mask) gives a
    /// clean non-zero perpendicular gradient right on the stream center line.
    /// </summary>
    internal static float SampleRiverSignedField(
        SN.Vector3 sphereDir,
        PlanetWaterPath path,
        SimplexNoise primary,
        SimplexNoise? meander,
        float coordinateRadius)
    {
        float freq = MathF.Max(0.0001f, path.Frequency) * MathF.Max(1f, coordinateRadius);
        float n1 = primary.Noise3D(
            sphereDir.X * freq,
            sphereDir.Y * freq,
            sphereDir.Z * freq);
        float n2 = meander != null
            ? meander.Noise3D(
                sphereDir.X * freq * 1.9f + 33.7f,
                sphereDir.Y * freq * 1.9f + 77.2f,
                sphereDir.Z * freq * 1.9f + 19.4f)
            : 0f;

        // FBM warps the channel so it traces downhill instead of a straight noise isoline.
        float n3 = primary.Noise3D(
            sphereDir.X * freq * 0.37f + 9.1f,
            sphereDir.Y * freq * 0.37f + 4.6f,
            sphereDir.Z * freq * 0.37f + 12.8f);
        return n1 + n2 * Math.Clamp(path.Meander, 0f, 2f) * 0.65f + n3 * 0.35f;
    }

    public static float SampleRiverMask(
        SN.Vector3 sphereDir,
        PlanetWaterPath path,
        SimplexNoise? primary,
        SimplexNoise? meander,
        BiomeMap? biomeMap,
        float widthOverride = -1f,
        float normalizedAltitude = -1f,
        float coordinateRadius = 1000f)
    {
        if (primary == null)
            return 0f;

        sphereDir = SN.Vector3.Normalize(sphereDir);
        // Frequencies are authored per world metre. Sampling only the unit direction
        // made the noise almost constant over a whole planet (e.g. Earth's 0.006
        // produced zero threshold crossings), so no river or stream could exist.
        float width = MathF.Max(0.001f, widthOverride > 0f ? widthOverride : path.Width);
        float line = MathF.Abs(SampleRiverSignedField(sphereDir, path, primary, meander, coordinateRadius));
        float wEff = MathF.Max(0.004f, width);
        float riverWater = 1f - Math.Clamp(line / wEff, 0f, 1f);
        if (riverWater <= 0f)
            return 0f;

        if (normalizedAltitude >= 0f)
        {
            float lo = Math.Clamp(path.MinAltitude, 0f, 1f);
            float hi = Math.Clamp(MathF.Max(path.MaxAltitude, lo + 0.02f), 0f, 1f);
            float env = Smooth01(lo - 0.05f, lo + 0.02f, normalizedAltitude)
                      * (1f - Smooth01(hi - 0.03f, hi + 0.06f, normalizedAltitude));
            riverWater *= env;
            if (riverWater <= 0f)
                return 0f;
        }

        var allowed = path.AllowedBiomes;
        if (allowed == null || allowed.Length == 0 || biomeMap == null)
            return riverWater;

        return riverWater * AllowedBiomeWeight(biomeMap.GetBiomes(sphereDir), allowed);
    }

    public static float SampleLegacyRiverMask(
        SN.Vector3 sphereDir,
        PlanetConfig config,
        SimplexNoise? primary,
        SimplexNoise? meander,
        BiomeMap biomeMap)
    {
        if (!config.HasRiver || primary == null)
            return 0f;

        return SampleRiverMask(sphereDir, new PlanetWaterPath
        {
            Width = config.RiverWidth,
            Depth = config.RiverDepth,
            Frequency = config.RiverFrequency,
            Meander = config.RiverMeander,
            AllowedBiomes = config.RiverAllowedBiomes ?? Array.Empty<string>()
        }, primary, meander, biomeMap, coordinateRadius: config.Radius);
    }

    static float AllowedBiomeWeight(BiomeBlend[] blends, string[] names)
    {
        float allowedWeight = 0f;
        for (int i = 0; i < blends.Length; i++)
        {
            for (int j = 0; j < names.Length; j++)
            {
                if (string.Equals(blends[i].Biome.Name, names[j], StringComparison.OrdinalIgnoreCase))
                {
                    allowedWeight += blends[i].Weight;
                    break;
                }
            }
        }
        return Math.Clamp(allowedWeight * 1.5f, 0f, 1f);
    }

    static float SpawnWaterWeight(BiomeBlend[] blends)
    {
        float w = 0f;
        for (int i = 0; i < blends.Length; i++)
        {
            if (blends[i].Biome.SpawnWater)
                w += blends[i].Weight;
        }
        return Math.Clamp(w, 0f, 1f);
    }

    static float MaskBiomeWeight(BiomeBlend[] blends, string[] maskBiomes)
    {
        if (maskBiomes == null || maskBiomes.Length == 0)
            return 1f;
        return AllowedBiomeWeight(blends, maskBiomes);
    }

    static float BodyMatchWeight(PlanetWaterBody body, BiomeBlend[] blends)
    {
        if (body.Kind == PlanetWaterBodyKind.Ocean)
        {
            float oceanW = body.MaskBiomes is { Length: > 0 }
                ? MaskBiomeWeight(blends, body.MaskBiomes)
                : SpawnWaterWeight(blends);
            // Beach only extends an existing ocean shoreline — never creates ocean alone.
            if (oceanW <= 0.05f)
                return oceanW;
            return MathF.Max(oceanW, AllowedBiomeWeight(blends, s_beachOnly));
        }
        if (body.MaskBiomes is { Length: > 0 })
            return MaskBiomeWeight(blends, body.MaskBiomes);
        return 1f;
    }

    /// <summary>Water paths at or above this altitude are highland streams, the ones waterfalls feed.</summary>
    public const float HighlandStreamAltitude = 0.18f;

    /// <summary>
    /// True when a stream channel runs with the slope instead of climbing it or cutting across it.
    /// Gentle ground has no slope to follow, so the channel is kept.
    /// </summary>
    public static bool ChannelFollowsDownhill(
        SN.Vector3 sphereDir,
        PlanetWaterPath path,
        SimplexNoise? riverPrimary,
        SimplexNoise? riverMeander,
        BiomeMap? biomeMap,
        float coordinateRadius,
        Func<SN.Vector3, float> groundHeight)
    {
        if (riverPrimary == null)
            return true;
        sphereDir = SN.Vector3.Normalize(sphereDir);
        float radius = MathF.Max(1f, coordinateRadius);
        float step = 4f / radius;
        Basis(sphereDir, out var e1, out var e2);

        // Differentiate the smooth signed channel field (not the folded |field| mask, whose
        // symmetric V-cusp at the center line cancelled the gradient and left uncarved spikes
        // down the exact middle of every stream).
        float FieldAt(SN.Vector3 dir) => SampleRiverSignedField(
            dir, path, riverPrimary, riverMeander, coordinateRadius);

        float f1 = FieldAt(SN.Vector3.Normalize(sphereDir + e1 * step));
        float f2 = FieldAt(SN.Vector3.Normalize(sphereDir - e1 * step));
        float f3 = FieldAt(SN.Vector3.Normalize(sphereDir + e2 * step));
        float f4 = FieldAt(SN.Vector3.Normalize(sphereDir - e2 * step));
        var fieldGrad = e1 * (f1 - f2) + e2 * (f3 - f4);
        // The channel runs along the zero-contour, perpendicular to the field gradient.
        var tangent = SN.Vector3.Cross(sphereDir, fieldGrad);
        if (tangent.LengthSquared() < 1e-10f)
            return true;
        tangent = SN.Vector3.Normalize(tangent);

        // A 4 m stencil follows every gully and rib, so a channel that is descending
        // overall gets punched into pieces. Judge the slope over a longer span.
        // The channel still has to run with that slope: a lower point somewhere
        // along the course is not enough, or water rounds a drop and climbs the wall.
        const float span = 18f;
        float wide = span / radius;
        float h1 = groundHeight(SN.Vector3.Normalize(sphereDir + e1 * wide));
        float h2 = groundHeight(SN.Vector3.Normalize(sphereDir - e1 * wide));
        float h3 = groundHeight(SN.Vector3.Normalize(sphereDir + e2 * wide));
        float h4 = groundHeight(SN.Vector3.Normalize(sphereDir - e2 * wide));
        var heightGrad = e1 * (h1 - h2) + e2 * (h3 - h4);
        float slope = heightGrad.Length() / (2f * span);
        if (!ChannelRunsDownhill(tangent, -heightGrad, slope))
            return false;
        if (slope < 0.05f)
            return true;

        var down = -heightGrad;
        if (SN.Vector3.Dot(tangent, down) < 0f)
            tangent = -tangent;
        float here = groundHeight(sphereDir);
        float downhill = groundHeight(SN.Vector3.Normalize(sphereDir + tangent * wide));
        return ChannelDescends(here, downhill, slope, span);
    }

    /// <summary>
    /// True when the channel loses height in its downhill direction over <paramref name="span"/> metres.
    /// </summary>
    public static bool ChannelDescends(float heightHere, float heightDownhill, float slope, float span)
    {
        if (slope < 0.05f)
            return true;
        float need = MathF.Max(0.45f, slope * span * 0.18f);
        return heightHere - heightDownhill >= need;
    }

    /// <summary>Stream tangent versus downhill. Slope is rise over run.</summary>
    public static bool ChannelRunsDownhill(SN.Vector3 channelTangent, SN.Vector3 downhill, float slope)
    {
        if (slope < 0.05f || downhill.LengthSquared() < 1e-10f || channelTangent.LengthSquared() < 1e-10f)
            return true;
        var flow = SN.Vector3.Normalize(channelTangent);
        var down = SN.Vector3.Normalize(downhill);
        if (SN.Vector3.Dot(flow, down) < 0f)
            flow = -flow;
        return SN.Vector3.Dot(flow, down) >= 0.5f;
    }

    static void Basis(SN.Vector3 dir, out SN.Vector3 e1, out SN.Vector3 e2)
    {
        var axis = MathF.Abs(dir.Y) < 0.9f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
        e1 = SN.Vector3.Normalize(SN.Vector3.Cross(dir, axis));
        e2 = SN.Vector3.Cross(dir, e1);
    }

    public static float ApplyWaterCarving(
        float baseHeight,
        SN.Vector3 sphereDir,
        PlanetConfig config,
        BiomeMap biomeMap,
        SimplexNoise? riverPrimary,
        SimplexNoise? riverMeander,
        PlanetClimateAtlas? climateAtlas = null,
        Func<SN.Vector3, float>? groundHeight = null)
    {
        float height = baseHeight;
        // River/lava channels end at the coast and stay clear of building flatten pads.
        bool channelLand = !IsBelowOcean(config, config.Radius + baseHeight, 0.5f)
            && !PlanetSurfaceUtility.InsideLandmarkPadZone(config, sphereDir);
        var paths = config.WaterPaths;
        if (channelLand && paths is { Length: > 0 })
        {
            for (int i = 0; i < paths.Length && i < MaxWaterPaths; i++)
            {
                var path = paths[i];
                float alt = biomeMap.NormalizeAltitude(baseHeight);
                float mask = SampleRiverMask(
                    sphereDir, path, riverPrimary, riverMeander, biomeMap, -1f, alt, config.Radius);
                if (mask <= 0f) continue;
                // On a slope the channel has to run downhill. A course that rounds a
                // drop or climbs a wall is left dry, including the main river.
                if (groundHeight != null
                    && !ChannelFollowsDownhill(sphereDir, path, riverPrimary, riverMeander, biomeMap, config.Radius, groundHeight))
                    continue;
                height -= path.Depth * Smooth01(0f, 1f, mask);
            }
        }
        else if (channelLand && config.HasRiver)
        {
            float mask = SampleLegacyRiverMask(sphereDir, config, riverPrimary, riverMeander, biomeMap);
            if (mask > 0f)
                height -= config.RiverDepth * Smooth01(0f, 1f, mask);
        }

        // Optional compile-time flow-accumulation channels (bake once on the height LUT).
        if (channelLand && config.UseFlowAccumulationRivers && climateAtlas is { HasFlowRivers: true })
        {
            float flow = climateAtlas.SampleFlowRiver(sphereDir);
            if (flow > 0.01f)
                height -= config.FlowRiverDepth * Smooth01(0f, 1f, flow);
        }

        //  LavaRiver troughs, WaterfallSpring plunge pools, Geyser mineral bowls
        if (channelLand && config.LavaRivers is { Length: > 0 })
        {
            float lavaMask = PlanetSurfaceUtility.SampleLavaRiverMask(config, sphereDir, biomeMap, out float lavaDepth, out _);
            if (lavaMask > 0.005f
                && !FreshWaterColumn(sphereDir, config, biomeMap, config.Radius + baseHeight, riverPrimary, riverMeander, climateAtlas))
                height -= MathF.Max(0.5f, lavaDepth) * Smooth01(0f, 1f, lavaMask);
        }

        if (channelLand && config.WaterfallSprings is { Length: > 0 })
        {
            float alt = biomeMap.NormalizeAltitude(height);
            float springMask = PlanetSurfaceUtility.SampleWaterfallSpringMask(config, sphereDir, alt, out float plungeDepth);
            if (springMask > 0.005f)
                height -= MathF.Max(0.5f, plungeDepth) * Smooth01(0f, 1f, springMask);
        }

        if (channelLand && config.Geysers is { Length: > 0 })
        {
            float geyserMask = PlanetSurfaceUtility.SampleGeyserPoolMask(config, sphereDir, biomeMap, out float poolDepth);
            if (geyserMask > 0.005f)
                height -= MathF.Max(0.5f, poolDepth) * Smooth01(0f, 1f, geyserMask);
        }

        var bodies = config.WaterBodies;
        if (bodies is { Length: > 0 })
        {
            float terrainR = config.Radius + height;
            var blends = biomeMap.GetBiomes(sphereDir);
            for (int i = 0; i < bodies.Length && i < MaxWaterBodies; i++)
            {
                var body = bodies[i];
                if (body.Kind == PlanetWaterBodyKind.Ocean)
                    continue;
                if (BodyMatchWeight(body, blends) <= 0.05f)
                    continue;

                float fillR = FillRadius(config, body.FillFraction);
                float basinDepth = fillR - terrainR;
                if (basinDepth < body.MinBasinDepth)
                    continue;

                height -= MathF.Min(4f, MathF.Max(0.5f, body.MinBasinDepth * 0.2f));
            }
        }

        return height;
    }

    // The shell asks this for shore sand and the water patch asks again for the
    // same vertex (same terrain radius unless dug). Remembered per thread.
    [ThreadStatic] static ColumnSampleMemo<PlanetWaterSurfaceSample>? t_waterMemo;

    static long WaterMemoTag(PlanetConfig config, BiomeMap biomeMap, PlanetClimateAtlas? climateAtlas)
        => unchecked((long)config.RecipeHash
                     ^ ((long)biomeMap.CacheVersion << 40)
                     ^ ((long)config.RuntimeLandmarkPadVersion << 50)
                     ^ ((long)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(biomeMap) << 8)
                     ^ (climateAtlas != null ? (long)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(climateAtlas) << 20 : 0L));

    public static PlanetWaterSurfaceSample SampleWaterSurface(
        SN.Vector3 sphereDir,
        PlanetConfig config,
        BiomeMap biomeMap,
        float terrainRadius,
        SimplexNoise? riverPrimary,
        SimplexNoise? riverMeander,
        Func<string, int> resolveBiomeIndex,
        PlanetClimateAtlas? climateAtlas = null,
        Func<SN.Vector3, float>? groundHeight = null)
    {
        if (sphereDir.LengthSquared() < 1e-8f)
            return PlanetWaterSurfaceSample.Empty;

        sphereDir = SN.Vector3.Normalize(sphereDir);
        var memo = t_waterMemo ??= new ColumnSampleMemo<PlanetWaterSurfaceSample>(2048);
        long tag = WaterMemoTag(config, biomeMap, climateAtlas) ^ (groundHeight != null ? 0x51A7L : 0L);
        ColumnSampleStats.Mine.WaterCalls++;
        if (memo.TryGet(config, tag, sphereDir, terrainRadius, out var cached))
            return cached;
        ColumnSampleStats.Mine.WaterEvals++;

        var sample = SampleWaterSurfaceCore(
            sphereDir, config, biomeMap, terrainRadius, riverPrimary, riverMeander, resolveBiomeIndex, climateAtlas, groundHeight);
        memo.Set(config, tag, sphereDir, terrainRadius, sample);
        return sample;
    }

    /// <summary>
    /// Water is classified from the undug crust so a dry pit does not turn into sea. A river
    /// has to follow the bed, though: where the ground was dug away, keep its depth and lower
    /// it onto the edited ground instead of leaving the sheet hanging at the old height. A dig
    /// covers at least three height texels, so on a 10 km planet that sheet was tens of metres wide.
    /// </summary>
    public static PlanetWaterSurfaceSample RestRiverOnDugBed(
        PlanetWaterSurfaceSample sample, float undugRadius, float editedRadius, PlanetConfig config)
    {
        if (sample.Kind != PlanetWaterKind.River || editedRadius >= undugRadius - 0.01f)
            return sample;
        // A river mouth already joined to the sea stays at sea level.
        if (MathF.Abs(sample.Radius - GetOceanFillRadius(config)) < 0.01f)
            return sample;
        return new PlanetWaterSurfaceSample(
            editedRadius + (sample.Radius - undugRadius),
            sample.Mask, sample.ShoreBiomeIndex, sample.Kind, sample.BodyIndex);
    }

    static bool FreshWaterColumn(
        SN.Vector3 sphereDir,
        PlanetConfig config,
        BiomeMap biomeMap,
        float terrainRadius,
        SimplexNoise? riverPrimary,
        SimplexNoise? riverMeander,
        PlanetClimateAtlas? climateAtlas)
    {
        if (IsBelowOcean(config, terrainRadius, 1.5f))
            return true;

        float alt = biomeMap.NormalizeAltitude(terrainRadius - config.Radius);
        var paths = config.WaterPaths;
        if (paths is { Length: > 0 })
        {
            for (int i = 0; i < paths.Length && i < MaxWaterPaths; i++)
            {
                if (SampleRiverMask(sphereDir, paths[i], riverPrimary, riverMeander, biomeMap, -1f, alt, config.Radius) > 0.02f)
                    return true;
            }
        }
        else if (config.HasRiver && SampleLegacyRiverMask(sphereDir, config, riverPrimary, riverMeander, biomeMap) > 0.02f)
            return true;

        if (config.UseFlowAccumulationRivers && climateAtlas is { HasFlowRivers: true }
            && climateAtlas.SampleFlowRiver(sphereDir) > 0.02f)
            return true;

        var bodies = config.WaterBodies;
        if (bodies is not { Length: > 0 })
            return false;

        float oceanFillR = GetOceanFillRadius(config);
        var blends = biomeMap.GetBiomes(sphereDir, alt);
        for (int i = 0; i < bodies.Length && i < MaxWaterBodies; i++)
        {
            var body = bodies[i];
            if (body.Kind == PlanetWaterBodyKind.Ocean)
                continue;
            if (BodyMatchWeight(body, blends) <= 0.05f)
                continue;
            float hole = oceanFillR - terrainRadius;
            if (hole < body.MinBasinDepth || terrainRadius >= oceanFillR)
                continue;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Water depth above the carved channel bed so the river surface stays level across
    /// the trench and tucked below the bank lip, instead of jumping above the bank where
    /// <paramref name="riverMask"/> tapers toward zero.
    /// </summary>
    internal static float RiverFillAboveBed(float channelDepth, float riverMask)
    {
        float depth = MathF.Max(0.5f, channelDepth);
        float carved = depth * Smooth01(0f, 1f, riverMask);
        float bankMargin = MathF.Min(depth * 0.35f, MathF.Max(0.25f, depth - 0.45f));
        return carved - bankMargin;
    }

    static PlanetWaterSurfaceSample SampleWaterSurfaceCore(
        SN.Vector3 sphereDir,
        PlanetConfig config,
        BiomeMap biomeMap,
        float terrainRadius,
        SimplexNoise? riverPrimary,
        SimplexNoise? riverMeander,
        Func<string, int> resolveBiomeIndex,
        PlanetClimateAtlas? climateAtlas,
        Func<SN.Vector3, float>? groundHeight)
    {
        bool belowOcean = IsBelowOcean(config, terrainRadius, 0.25f);
        bool nearBuilding = PlanetSurfaceUtility.InsideLandmarkPadZone(config, sphereDir);
        if (!belowOcean
            && PlanetSurfaceUtility.TryGetLavaLake(config, sphereDir, terrainRadius, out float lavaR, out float magma, out string? lavaBiome)
            && magma > 0.05f
            && lavaR > terrainRadius + 0.05f)
        {
            int shoreIdx = resolveBiomeIndex(string.IsNullOrWhiteSpace(lavaBiome) ? "Volcanic" : lavaBiome!);
            if (shoreIdx < 0) shoreIdx = resolveBiomeIndex("Volcanic");
            if (shoreIdx < 0) shoreIdx = resolveBiomeIndex("Mountains");
            if (shoreIdx < 0) shoreIdx = resolveBiomeIndex("Beach");
            if (shoreIdx < 0) shoreIdx = 0;
            return new PlanetWaterSurfaceSample(
                lavaR, Math.Clamp(magma, 0.4f, 1f), shoreIdx, PlanetWaterKind.Lava, 6);
        }

        // LavaRiver channels — stay inland of the coast so the water mesh never
        // bridges a lava ribbon into the ocean sheet (cliff wedges / mixed quads).
        // Skip volcano cone walls (caldera lakes are handled above).
        float lavaCoastMargin = MathF.Max(8f, config.Radius * 0.0008f);
        bool lavaCoastClear = !IsBelowOcean(config, terrainRadius, lavaCoastMargin);
        bool onVolcanoSkirt = PlanetSurfaceUtility.SampleVolcanoRockMask(config, sphereDir) > 0.28f
            && PlanetSurfaceUtility.SampleMagmaBowl(config, sphereDir) < 0.04f;
        if (!belowOcean && !nearBuilding && lavaCoastClear && !onVolcanoSkirt && config.LavaRivers is { Length: > 0 })
        {
            float lavaMask = PlanetSurfaceUtility.SampleLavaRiverMask(config, sphereDir, biomeMap, out float lavaDepth, out string lavaTargetBiome);
            if (lavaMask > 0.12f
                && !FreshWaterColumn(sphereDir, config, biomeMap, terrainRadius, riverPrimary, riverMeander, climateAtlas))
            {
                // The bed is already carved by depth * mask. Fill most of that
                // trench, but stay under the bank lip. A 0.65 m skin was buried
                // by the shell and only showed where the channel met water.
                float carved = MathF.Max(0.5f, lavaDepth) * Smooth01(0f, 1f, lavaMask);
                float lavaFill = MathF.Min(MathF.Max(0.9f, carved * 0.62f), carved - 0.25f);
                if (lavaFill >= 0.55f)
                {
                    int shoreIdx = resolveBiomeIndex(lavaTargetBiome);
                    if (shoreIdx < 0) shoreIdx = resolveBiomeIndex("Volcanic");
                    if (shoreIdx < 0) shoreIdx = resolveBiomeIndex("Mountains");
                    if (shoreIdx < 0) shoreIdx = 0;
                    float lavaSurfR = terrainRadius + lavaFill;
                    return new PlanetWaterSurfaceSample(
                        lavaSurfR, Math.Clamp(lavaMask, 0.35f, 1f), shoreIdx, PlanetWaterKind.Lava, 6);
                }
            }
        }

        //  Geyser warm pools & WaterfallSpring plunge pools
        if (!belowOcean && !nearBuilding && config.Geysers is { Length: > 0 })
        {
            float gyMask = PlanetSurfaceUtility.SampleGeyserPoolMask(config, sphereDir, biomeMap, out float poolDepth);
            if (gyMask > 0.18f)
            {
                int shoreIdx = resolveBiomeIndex("Volcanic");
                if (shoreIdx < 0) shoreIdx = resolveBiomeIndex("Beach");
                if (shoreIdx < 0) shoreIdx = 0;
                float poolR = terrainRadius + MathF.Max(0.35f, poolDepth * 0.45f * gyMask);
                return new PlanetWaterSurfaceSample(
                    poolR, Math.Clamp(gyMask, 0.35f, 1f), shoreIdx, PlanetWaterKind.Pond, 0);
            }
        }

        if (!belowOcean && !nearBuilding && config.WaterfallSprings is { Length: > 0 })
        {
            float altSpring = biomeMap.NormalizeAltitude(terrainRadius - config.Radius);
            float spMask = PlanetSurfaceUtility.SampleWaterfallSpringMask(config, sphereDir, altSpring, out float plungeDepth);
            if (spMask > 0.15f)
            {
                float fill = RiverFillAboveBed(plungeDepth, spMask);
                if (fill > 0.08f)
                {
                    int shoreIdx = resolveBiomeIndex("Beach");
                    if (shoreIdx < 0) shoreIdx = 0;
                    float poolR = terrainRadius + fill;
                    return new PlanetWaterSurfaceSample(
                        poolR, Math.Clamp(spMask, 0.35f, 1f), shoreIdx, PlanetWaterKind.River, 0);
                }
            }
        }

        // Altitude matters: Ocean is MaxAltitude ~0.2. Ignoring it classifies wet
        // midland as Ocean and floods hillsides around the deep basins.
        float alt = biomeMap.NormalizeAltitude(terrainRadius - config.Radius);
        var blends = biomeMap.GetBiomes(sphereDir, alt);

        if (!UsesMultiLevelWater(config))
        {
            float biomeWater = SpawnWaterWeight(blends);
            float riverWater = nearBuilding ? 0f : SampleLegacyRiverMask(sphereDir, config, riverPrimary, riverMeander, biomeMap);
            float flowWater = (!nearBuilding && config.UseFlowAccumulationRivers && climateAtlas is { HasFlowRivers: true })
                ? climateAtlas.SampleFlowRiver(sphereDir)
                : 0f;
            float maxRiver = MathF.Max(riverWater, flowWater);
            float mask = Math.Clamp(Math.Max(biomeWater, maxRiver), 0f, 1f);
            if (mask <= 0.01f)
                return PlanetWaterSurfaceSample.Empty;

            float radius = config.SeaLevel;
            if (maxRiver > biomeWater)
            {
                // Carving already lowered the bed; keep the water level below the bank lip
                // across the full channel cross-section so outer rims stay dry.
                float depth = flowWater >= riverWater ? config.FlowRiverDepth : config.RiverDepth;
                float fill = RiverFillAboveBed(depth, maxRiver);
                radius = terrainRadius + fill;
            }

            if (radius <= terrainRadius + 0.05f)
                return PlanetWaterSurfaceSample.Empty;

            int shoreIdx = resolveBiomeIndex("Beach");
            if (shoreIdx < 0) shoreIdx = 0;
            return new PlanetWaterSurfaceSample(
                radius,
                mask,
                shoreIdx,
                maxRiver > biomeWater ? PlanetWaterKind.River : PlanetWaterKind.Ocean,
                0);
        }

        float bestRadius = 0f;
        float bestMask = 0f;
        int bestShore = 0;
        PlanetWaterKind bestKind = PlanetWaterKind.None;
        int bestBodyIndex = -1;
        float bestScore = 0f;
        float oceanFillR = GetOceanFillRadius(config);

        var bodies = config.WaterBodies!;
        for (int i = 0; i < bodies.Length && i < MaxWaterBodies; i++)
        {
            var body = bodies[i];
            float match = BodyMatchWeight(body, blends);
            if (match <= 0.05f)
                continue;

            float fillR = oceanFillR;
            if (body.Kind == PlanetWaterBodyKind.Ocean)
            {
                // Continents stay dry even when the classifier still says Ocean.
                if (!PlanetSurfaceUtility.IsOceanBasinColumn(config, sphereDir))
                    continue;
                if (alt > 0.11f)
                    continue;
            }
            else
            {
                // Inland water sits in a real hole. Wetlands stay damp ground —
                // they must not mint a swim-deep sheet across moist flats.
                float hole = oceanFillR - terrainRadius;
                if (hole < body.MinBasinDepth)
                    continue;
                fillR = terrainRadius + MathF.Min(4.5f, hole * 0.22f);
            }
            if (terrainRadius >= fillR)
                continue;

            float basinDepth = fillR - terrainRadius;
            if (body.Kind != PlanetWaterBodyKind.Ocean && basinDepth < 0.4f)
                continue;

            float mask = body.Kind == PlanetWaterBodyKind.Ocean
                ? Math.Clamp(match, 0.35f, 1f)
                : Math.Clamp(match * basinDepth / MathF.Max(1f, body.MinBasinDepth * 2f), 0.25f, 1f);

            int shoreIdx = resolveBiomeIndex(body.ShoreBiomeName);
            if (shoreIdx < 0) shoreIdx = 0;

            // Score by how well the body fits this column — not by who has the
            // highest water table (that always picked lakes at mountain mid-height).
            float score = match * (1f + basinDepth * 0.05f);
            if (body.Kind == PlanetWaterBodyKind.Ocean)
                score += 0.5f;
            if (score >= bestScore)
            {
                bestScore = score;
                bestRadius = fillR;
                bestMask = mask;
                bestShore = shoreIdx;
                bestKind = body.Kind switch
                {
                    PlanetWaterBodyKind.Lake => PlanetWaterKind.Lake,
                    PlanetWaterBodyKind.Pond => PlanetWaterKind.Pond,
                    _ => PlanetWaterKind.Ocean
                };
                bestBodyIndex = i;
            }
        }

        var paths = config.WaterPaths;
        if (!belowOcean && !nearBuilding && paths is { Length: > 0 })
        {
            for (int i = 0; i < paths.Length && i < MaxWaterPaths; i++)
            {
                var path = paths[i];
                float streamAlt = biomeMap.NormalizeAltitude(terrainRadius - config.Radius);
                float riverMask = SampleRiverMask(
                    sphereDir, path, riverPrimary, riverMeander, biomeMap, -1f, streamAlt, config.Radius);
                if (riverMask <= 0f)
                    continue;
                if (groundHeight != null
                    && !ChannelFollowsDownhill(sphereDir, path, riverPrimary, riverMeander, biomeMap, config.Radius, groundHeight))
                    continue;

                float fill = RiverFillAboveBed(path.Depth, riverMask);
                if (fill <= 0.05f)
                    continue;
                // Highland channels sit level inside their carved banks. Only lowland mouths join the ocean fill.
                float riverR = terrainRadius + fill;
                bool highland = streamAlt >= path.MinAltitude + 0.04f;
                if (path.FlowToOcean && !highland && terrainRadius < oceanFillR)
                    riverR = oceanFillR;

                int sandIdx = resolveBiomeIndex(path.SandBiomeName);
                if (sandIdx < 0) sandIdx = bestShore;

                if (riverR >= bestRadius || bestKind == PlanetWaterKind.None)
                {
                    bestRadius = riverR;
                    bestMask = MathF.Max(bestMask, riverMask);
                    bestShore = sandIdx;
                    bestKind = PlanetWaterKind.River;
                    bestBodyIndex = i;
                }
            }
        }
        else if (!belowOcean && !nearBuilding && config.HasRiver)
        {
            float riverMask = SampleLegacyRiverMask(sphereDir, config, riverPrimary, riverMeander, biomeMap);
            if (riverMask > 0f)
            {
                float fill = RiverFillAboveBed(config.RiverDepth, riverMask);
                if (fill > 0.05f)
                {
                    float riverR = terrainRadius + fill;
                    if (riverR >= bestRadius || bestKind == PlanetWaterKind.None)
                    {
                        bestRadius = riverR;
                        bestMask = MathF.Max(bestMask, riverMask);
                        bestKind = PlanetWaterKind.River;
                    }
                }
            }
        }

        if (!belowOcean && !nearBuilding && config.UseFlowAccumulationRivers && climateAtlas is { HasFlowRivers: true })
        {
            float flow = climateAtlas.SampleFlowRiver(sphereDir);
            if (flow > 0.01f)
            {
                float fill = RiverFillAboveBed(config.FlowRiverDepth, flow);
                if (fill > 0.05f)
                {
                    float flowR = terrainRadius + fill;
                    if (flowR >= bestRadius || bestKind == PlanetWaterKind.None)
                    {
                        bestRadius = flowR;
                        bestMask = MathF.Max(bestMask, flow);
                        bestKind = PlanetWaterKind.River;
                    }
                }
            }
        }

        if (bestMask <= 0.01f || bestRadius <= terrainRadius + 0.05f)
            return PlanetWaterSurfaceSample.Empty;

        return new PlanetWaterSurfaceSample(bestRadius, bestMask, bestShore, bestKind, bestBodyIndex);
    }

    public static (int biomeIndex, float weight)? SampleSandWeight(
        SN.Vector3 sphereDir,
        PlanetConfig config,
        BiomeMap biomeMap,
        float terrainRadius,
        SimplexNoise? riverPrimary,
        SimplexNoise? riverMeander,
        Func<string, int> resolveBiomeIndex)
    {
        if (sphereDir.LengthSquared() < 1e-8f)
            return null;

        sphereDir = SN.Vector3.Normalize(sphereDir);
        var blends = biomeMap.GetBiomes(sphereDir);
        bool belowOcean = IsBelowOcean(config, terrainRadius, 0.25f);
        float bestW = 0f;
        int bestIdx = resolveBiomeIndex("Beach");
        if (bestIdx < 0) bestIdx = 0;

        var paths = config.WaterPaths;
        if (!belowOcean && paths is { Length: > 0 })
        {
            for (int i = 0; i < paths.Length && i < MaxWaterPaths; i++)
            {
                var path = paths[i];
                float core = SampleRiverMask(
                    sphereDir, path, riverPrimary, riverMeander, biomeMap,
                    coordinateRadius: config.Radius);
                float sandW = MathF.Max(path.Width, path.SandWidth);
                float bank = SampleRiverMask(
                    sphereDir, path, riverPrimary, riverMeander, biomeMap, sandW,
                    coordinateRadius: config.Radius);
                float bandW = MathF.Max(0f, bank - core);
                bandW = MathF.Max(bandW, core * (1f - core) * 2f);
                if (bandW > bestW)
                {
                    bestW = bandW;
                    int idx = resolveBiomeIndex(path.SandBiomeName);
                    if (idx >= 0) bestIdx = idx;
                }
            }
        }
        else if (!belowOcean && config.HasRiver)
        {
            var legacy = new PlanetWaterPath
            {
                Width = config.RiverWidth,
                Depth = config.RiverDepth,
                Frequency = config.RiverFrequency,
                Meander = config.RiverMeander,
                AllowedBiomes = config.RiverAllowedBiomes ?? Array.Empty<string>(),
                SandWidth = MathF.Max(config.RiverWidth * 2.5f, 0.04f),
                SandBiomeName = "Beach"
            };
            float core = SampleRiverMask(
                sphereDir, legacy, riverPrimary, riverMeander, biomeMap,
                coordinateRadius: config.Radius);
            float bank = SampleRiverMask(
                sphereDir, legacy, riverPrimary, riverMeander, biomeMap, legacy.SandWidth,
                coordinateRadius: config.Radius);
            bestW = MathF.Max(0f, bank - core);
            bestW = MathF.Max(bestW, core * (1f - core) * 2f);
        }

        var bodies = config.WaterBodies;
        if (bodies is { Length: > 0 })
        {
            for (int i = 0; i < bodies.Length && i < MaxWaterBodies; i++)
            {
                var body = bodies[i];
                if (BodyMatchWeight(body, blends) <= 0.05f && body.Kind != PlanetWaterBodyKind.Ocean)
                    continue;

                float fillR = body.Kind == PlanetWaterBodyKind.Ocean
                    ? GetOceanFillRadius(config)
                    : FillOceanRadius(config, body.FillFraction);
                float band = MathF.Max(2f, body.ShoreWidth * MathF.Max(1f, config.Radius));

                // Beach sand is dry shoreline only. Anything submerged is covered by
                // the water mesh — painting Beach there is the tan "fake water" users see.
                if (terrainRadius < fillR - 0.25f)
                    continue;

                float distAbove = terrainRadius - fillR;
                float shoreW = 1f - Math.Clamp(distAbove / band, 0f, 1f);
                shoreW = Smooth01(0.2f, 1f, shoreW);
                if (shoreW > bestW)
                {
                    bestW = shoreW;
                    int idx = resolveBiomeIndex(body.ShoreBiomeName);
                    if (idx >= 0) bestIdx = idx;
                }
            }
        }
        else
        {
            float dist = MathF.Abs(terrainRadius - config.SeaLevel);
            float band = MathF.Max(2f, 0.03f * MathF.Max(1f, config.Radius));
            float seaShoreW = Smooth01(0.2f, 1f, 1f - Math.Clamp(dist / band, 0f, 1f));
            if (SpawnWaterWeight(blends) > 0.05f)
                bestW = MathF.Max(bestW, seaShoreW);
        }

        //  Charred volcanic banks along LavaRiver channels (same coast clearance as the sheet)
        if (!belowOcean && !IsBelowOcean(config, terrainRadius, MathF.Max(4f, config.Radius * 0.00045f))
            && config.LavaRivers is { Length: > 0 })
        {
            float core = PlanetSurfaceUtility.SampleLavaRiverMask(config, sphereDir, biomeMap, out _, out string lavaBiome, 1f);
            float charMul = 1f;
            for (int i = 0; i < config.LavaRivers.Length; i++)
            {
                var lr = config.LavaRivers[i];
                if (lr.Width > 1e-4f && lr.BankCharWidth > lr.Width)
                    charMul = MathF.Max(charMul, lr.BankCharWidth / lr.Width);
            }
            float bank = PlanetSurfaceUtility.SampleLavaRiverMask(config, sphereDir, biomeMap, out _, out _, MathF.Max(1.4f, charMul));
            float charW = MathF.Max(0f, bank - core * 0.6f);
            if (charW > bestW)
            {
                bestW = charW;
                int vIdx = resolveBiomeIndex(lavaBiome);
                if (vIdx < 0) vIdx = resolveBiomeIndex("Volcanic");
                if (vIdx < 0) vIdx = resolveBiomeIndex("Mountains");
                if (vIdx >= 0) bestIdx = vIdx;
            }
        }

        if (bestW <= 0.02f)
            return null;

        float climateScale = biomeMap.SampleShoreClimateWeight(sphereDir);
        float finalW = Math.Clamp(bestW * 0.9f * climateScale, 0f, 1f);
        if (finalW <= 0.02f)
            return null;
        return (bestIdx, finalW);
    }

    public static void ApplySandBlend(ref SN.Vector4 blendIdx, ref SN.Vector4 blendWt, int sandIndex, float sandWeight)
    {
        sandWeight = Math.Clamp(sandWeight, 0f, 1f);
        if (sandWeight < 0.01f)
            return;

        float keep = 1f - sandWeight;
        blendWt *= keep;
        blendIdx = new SN.Vector4(sandIndex, blendIdx.X, blendIdx.Y, blendIdx.Z);
        blendWt = new SN.Vector4(sandWeight, blendWt.X, blendWt.Y, blendWt.Z);
        float sum = blendWt.X + blendWt.Y + blendWt.Z + blendWt.W;
        if (sum > 1e-5f)
            blendWt /= sum;
    }

    static float Smooth01(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / MathF.Max(1e-5f, edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
