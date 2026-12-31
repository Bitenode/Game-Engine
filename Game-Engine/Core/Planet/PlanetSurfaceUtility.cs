using System;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Biome.Graph;
using Game_Engine.Core.Noise;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

public static class PlanetSurfaceUtility
{
    static readonly CellularNoise s_fallbackCellular = new(11500);

    /// <summary>When &gt; 0, landmark pad flatten is skipped (used while sampling pad base heights).</summary>
    [ThreadStatic] static int s_landmarkPadDepth;

    /// <summary>
    /// Evaluate a node's compiled Mask input from <see cref="PlanetConfig.ScalarGraph"/>.
    /// Returns 1f when the node is unmasked. Thread-safe and allocation-free.
    /// </summary>
    public static float SampleNodeMask(PlanetConfig config, string nodeId, SN.Vector3 sphereDir, float normalizedAlt)
    {
        var graph = config.ScalarGraph;
        var slots = config.NodeMaskSlots;
        if (graph == null || slots == null || slots.Count == 0 || string.IsNullOrEmpty(nodeId))
            return 1f;
        if (!slots.TryGetValue(nodeId, out int slot) || slot < 0)
            return 1f;

        float alt = Math.Clamp(normalizedAlt, 0f, 1f);
        ColumnSampleStats.Mine.NodeMaskCalls++;

        // Every mask (ecotone, lava river, geyser, spring, archipelago…) is asked
        // for the same vertex, and Evaluate walks the whole program up to the slot
        // each time. Walk it once per (direction, altitude) and keep all masks.
        var memo = t_nodeMask ??= new NodeMaskMemo();
        if (!ReferenceEquals(memo.Graph, graph) || !ReferenceEquals(memo.Slots, slots))
            memo.Bind(graph, slots);

        // Most masks are plain noise over the direction. One terrain height asks for them at
        // several altitudes, so those are kept per direction and only masks that read the
        // altitude are worked out again.
        bool fixedMask = memo.AnyAltitude.SlotIndex.TryGetValue(slot, out int si);
        var table = fixedMask ? memo.AnyAltitude : memo.ByAltitude;
        if (!fixedMask && !table.SlotIndex.TryGetValue(slot, out si))
            return Math.Clamp(graph.Evaluate(slot, MakeMaskContext(config, sphereDir, alt)), 0f, 1f);
        if (fixedMask)
            alt = 0f;

        int count = table.SlotIds.Length;
        int h = ColumnSampleMemo<float>.Hash(sphereDir, alt) & (NodeMaskTable.Capacity - 1);
        if (!(table.Valid[h] && table.Alt[h] == alt && table.Dir[h] == sphereDir))
        {
            var ctx = MakeMaskContext(config, sphereDir, alt);
            graph.EvaluateSlots(table.SlotIds, table.NeededOps, in ctx, table.Values.AsSpan(h * count, count));
            table.Dir[h] = sphereDir;
            table.Alt[h] = alt;
            table.Valid[h] = true;
            ColumnSampleStats.Mine.NodeMaskEvals++;
        }
        return Math.Clamp(table.Values[h * count + si], 0f, 1f);
    }

    static BiomeEvalContext MakeMaskContext(PlanetConfig config, SN.Vector3 sphereDir, float alt)
    {
        float lat = Math.Clamp(sphereDir.Y, -1f, 1f);
        float lon = MathF.Atan2(sphereDir.Z, sphereDir.X) / MathF.PI;
        return new BiomeEvalContext
        {
            Latitude = lat,
            Longitude = lon,
            Altitude = alt,
            SphereX = sphereDir.X,
            SphereY = sphereDir.Y,
            SphereZ = sphereDir.Z,
            Seed = config.Seed,
        };
    }

    [ThreadStatic] static NodeMaskMemo? t_nodeMask;

    sealed class NodeMaskMemo
    {
        public CompiledScalarGraph? Graph;
        public System.Collections.Generic.Dictionary<string, int>? Slots;
        public readonly NodeMaskTable AnyAltitude = new();
        public readonly NodeMaskTable ByAltitude = new();

        public void Bind(CompiledScalarGraph graph, System.Collections.Generic.Dictionary<string, int> slots)
        {
            Graph = graph;
            Slots = slots;
            AnyAltitude.Bind(graph, slots, readsAltitude: false);
            ByAltitude.Bind(graph, slots, readsAltitude: true);
        }
    }

    sealed class NodeMaskTable
    {
        public const int Capacity = 2048;
        public bool[]? NeededOps;
        public int[] SlotIds = Array.Empty<int>();
        public readonly System.Collections.Generic.Dictionary<int, int> SlotIndex = new();
        public readonly SN.Vector3[] Dir = new SN.Vector3[Capacity];
        public readonly float[] Alt = new float[Capacity];
        public readonly bool[] Valid = new bool[Capacity];
        public float[] Values = Array.Empty<float>();

        public void Bind(CompiledScalarGraph graph, System.Collections.Generic.Dictionary<string, int> slots, bool readsAltitude)
        {
            SlotIndex.Clear();
            var ids = new System.Collections.Generic.List<int>(slots.Count);
            foreach (var kv in slots)
            {
                if (kv.Value < 0 || SlotIndex.ContainsKey(kv.Value))
                    continue;
                if (graph.DependsOnAltitude(kv.Value) != readsAltitude)
                    continue;
                SlotIndex[kv.Value] = ids.Count;
                ids.Add(kv.Value);
            }
            SlotIds = ids.ToArray();
            NeededOps = graph.FindNeededOps(SlotIds);
            int need = Capacity * Math.Max(1, SlotIds.Length);
            if (Values.Length < need)
                Values = new float[need];
            Array.Clear(Valid);
        }
    }
    public static float SampleHeight(
        PlanetConfig config,
        BiomeMap biomeMap,
        FractalNoise[] biomeNoises,
        FractalNoise? erosionNoise,
        FractalNoise? ridgeNoise,
        FractalNoise? basinNoise,
        SN.Vector3 sphereDir)
    {
        float radius = config.Radius;
        var blends = biomeMap.GetBiomes(sphereDir);
        float nx = sphereDir.X * radius;
        float ny = sphereDir.Y * radius;
        float nz = sphereDir.Z * radius;

        // The two passes below mostly blend the same biomes, so each noise is sampled once.
        Span<float> samples = stackalloc float[biomeNoises.Length];
        samples.Fill(float.NaN);

        float Accumulate(BiomeBlend[] src, Span<float> samples)
        {
            float h = 0f;
            for (int b = 0; b < src.Length && b < 4; b++)
            {
                var biome = src[b].Biome;
                float w = src[b].Weight;
                int idx = Math.Clamp(biome.BiomeIndex, 0, biomeNoises.Length - 1);
                float sample = samples[idx];
                if (float.IsNaN(sample))
                    samples[idx] = sample = biomeNoises[idx].Sample3D(nx, ny, nz);
                if (biome.NoiseMode == "Ridged") sample = sample * 0.7f - 0.3f;
                else if (biome.NoiseMode == "Billow") sample = sample * 0.8f;
                // Compress biome amplitude so Ocean(5) next to Mountains(85)
                // cannot build a one-triangle pyramid. Ranges come from geology.
                float amp = biome.HeightAmplitude;
                amp = 10f + (amp - 10f) * 0.42f;
                h += amp * sample * w;
            }
            return h;
        }

        float height = Accumulate(blends, samples);
        float altitude = biomeMap.NormalizeAltitude(height);
        blends = biomeMap.GetBiomes(sphereDir, altitude);
        height = Accumulate(blends, samples);

        if (erosionNoise != null && blends.Length > 0)
        {
            float totalErosion = 0f;
            for (int b = 0; b < blends.Length && b < 4; b++)
            {
                var biome = blends[b].Biome;
                if (biome.ErosionStrength <= 0f) continue;
                float freq = biome.ErosionFrequency;
                float e = Math.Clamp(erosionNoise.Sample3D(nx * freq, ny * freq, nz * freq), 0f, 1f);
                totalErosion += e * biome.ErosionStrength * 5f * blends[b].Weight;
            }
            height -= totalErosion;
        }

        if (ridgeNoise != null && config.RidgeStrength > 0f)
        {
            float ridge = Math.Clamp(ridgeNoise.Sample3D(nx, ny, nz), 0f, 1f);
            height += ridge * config.RidgeStrength * 24f;
        }

        if (basinNoise != null && config.BasinStrength > 0f)
        {
            float basin = 1f - Math.Clamp(basinNoise.Sample3D(nx, ny, nz), 0f, 1f);
            basin *= basin;
            height -= basin * config.BasinStrength * 18f;
        }

        height = ApplyGraphGeology(config, sphereDir, height, biomeMap);
        height = ApplyIceSheetRaise(config, sphereDir, height, biomeMap);
        height = ApplyWetlandFloodDip(config, sphereDir, height, biomeMap);
        height = ApplyLandmarkPad(config, sphereDir, height);
        return height;
    }

    /// <summary>
    /// Lower crust slightly on wetland-targeted biomes so water fill sits in a hollow.
    /// </summary>
    public static float ApplyWetlandFloodDip(PlanetConfig config, SN.Vector3 sphereDir, float height, BiomeMap? biomeMap)
    {
        if (config.Wetlands is not { Length: > 0 } || biomeMap == null)
            return height;

        var blends = biomeMap.GetBiomes(sphereDir, biomeMap.NormalizeAltitude(height));
        if (blends == null || blends.Length == 0)
            return height;

        float dip = 0f;
        for (int w = 0; w < config.Wetlands.Length; w++)
        {
            var wet = config.Wetlands[w];
            float flood = Math.Clamp(wet.FloodDepth, 0f, 8f);
            if (flood <= 0.01f) continue;
            string target = wet.TargetBiome ?? "";
            bool hasTarget = !string.IsNullOrWhiteSpace(target);
            for (int b = 0; b < blends.Length && b < 4; b++)
            {
                var biome = blends[b].Biome;
                string name = biome.Name ?? "";
                bool match = hasTarget
                    ? string.Equals(name, target, StringComparison.OrdinalIgnoreCase)
                    : (!biome.SpawnWater && biome.MaxMoisture >= 0.7f);
                if (!match) continue;
                dip = MathF.Max(dip, flood * blends[b].Weight);
            }
        }
        return height - dip;
    }

    /// <summary>
    /// Raise cold polar crust slightly when IceSheet recipes are present.
    /// </summary>
    public static float ApplyIceSheetRaise(PlanetConfig config, SN.Vector3 sphereDir, float height, BiomeMap? biomeMap)
    {
        if (config.IceSheets is not { Length: > 0 } || biomeMap == null)
            return height;

        float polar = Math.Clamp((MathF.Abs(sphereDir.Y) - 0.86f) / 0.10f, 0f, 1f);
        if (polar <= 0.02f)
            return height;

        float alt = Math.Clamp(height / Math.Max(20f, 80f), 0f, 1f);
        float temp = biomeMap.GetTemperature(sphereDir, alt);
        float raise = 0f;
        for (int i = 0; i < config.IceSheets.Length; i++)
        {
            var s = config.IceSheets[i];
            if (temp > s.MaxTemperature)
                continue;
            float cold = Math.Clamp((s.MaxTemperature - temp) / Math.Max(0.05f, s.MaxTemperature), 0f, 1f);
            float cov = Math.Clamp(s.Coverage, 0f, 1f);
            raise = MathF.Max(raise, cold * cov * polar * Math.Clamp(s.Thickness, 0f, 80f));
        }
        return height + raise;
    }

    /// <summary>
    /// Continent shelves, craters, volcanoes, coastal cliffs, and landforms from the biome graph.
    /// Ocean water then sits in the carved basins instead of a sphere over the land.
    /// </summary>
    public static float ApplyGraphGeology(PlanetConfig config, SN.Vector3 sphereDir, float height)
        => ApplyGraphGeology(config, sphereDir, height, biomeMap: null);

    public static float ApplyGraphGeology(PlanetConfig config, SN.Vector3 sphereDir, float height, BiomeMap? biomeMap)
    {
        if (sphereDir.LengthSquared() < 1e-12f)
            return height;
        sphereDir = SN.Vector3.Normalize(sphereDir);

        var n = config.GeologyNoise;
        float baseContinentLand = SampleBaseContinentLand(config, sphereDir, n);
        float land = SampleContinentLand(config, sphereDir, n);
        float oceanFloor = -10f;
        if (config.Continents is { Length: > 0 })
        {
            // Narrow coastal band: a real cliff face instead of a 200 m ramp
            // that LOD turns into two triangles.
            float shelf = MathF.Max(height, 8f);
            float k = Smooth01(0.50f, 0.57f, land);
            height = oceanFloor + (shelf - oceanFloor) * k;
        }

        if (n != null && land > 0.42f)
        {
            // When explicit MountainRange nodes are authored, keep the built-in continent
            // relief gentle and broad so it never stacks spiky ridges on top of real ranges.
            bool hasAuthoredRanges = config.MountainRanges is { Length: > 0 };
            float legacyScale = hasAuthoredRanges ? 0.26f : 0.72f;
            float landScale = PlanetConfig.ReliefScale(config.Radius);
            float inland = Smooth01(0.48f, 0.78f, land);
            float r1 = SoftRidge(n.Noise3D(
                sphereDir.X * 2.1f + 1.4f, sphereDir.Y * 2.1f, sphereDir.Z * 2.1f - 0.7f), 0.045f);
            float r2 = SoftRidge(n.Noise3D(
                sphereDir.X * 4.8f - 4.2f, sphereDir.Y * 4.8f + 2.1f, sphereDir.Z * 4.8f), 0.055f);
            float ranges = r1 * (0.62f + 0.38f * r2);
            height += ranges * inland * 34f * legacyScale * landScale;

            // Inland massifs + strata. Keep this off the coastal band so LOD
            // does not turn high-frequency ridges into pyramid teeth.
            float massif = inland * Smooth01(0.28f, 0.70f, ranges);
            if (massif > 0.04f)
            {
                float m0 = SoftRidge(n.Noise3D(
                    sphereDir.X * 1.08f - 3.1f, sphereDir.Y * 1.08f + 0.6f, sphereDir.Z * 1.08f + 2.2f), 0.05f);
                float m1 = SoftRidge(n.Noise3D(
                    sphereDir.X * 3.1f + 8.4f, sphereDir.Y * 3.1f - 1.7f, sphereDir.Z * 3.1f), 0.06f);
                float crag = m0 * (0.65f + 0.35f * m1);
                height += crag * massif * 24f * legacyScale * landScale;

                float terrace = n.Noise3D(
                    sphereDir.X * 4.2f + 19f, sphereDir.Y * 4.2f, sphereDir.Z * 4.2f - 6f) * 0.5f + 0.5f;
                float step = MathF.Floor(terrace * 6f) / 6f;
                height += (step - 0.5f) * 5f * massif * crag * legacyScale * landScale;
            }
        }

        // Evaluate volcano footprint and height contribution up front so craters,
        // cliffs, plateaus, canyons, terraces, and POIs all yield to the cone/caldera,
        // while leveling the pedestal and adding volcanoAdd at the end guarantees a
        // symmetrical level crater rim and flat-bottomed caldera even on steep hillsides.
        float volcanoInfluence = 0f;
        float volcanoAdd = 0f;
        float volcanoPedestalBlend = 0f;
        float volcanoPedestalH = 0f;
        bool insideVolcanoCone = false;
        var volcanoes = config.Volcanoes;
        if (volcanoes != null && n != null)
        {
            float columnFade = VolcanoColumnFade(land);
            for (int i = 0; i < volcanoes.Length; i++)
            {
                var v = volcanoes[i];
                if (!TryMatchInlandVolcano(config, n, sphereDir, v, i, out float t, out var hit))
                    continue;
                insideVolcanoCone = true;
                float caldera = VolcanoCalderaFraction(v.CalderaRadius, v.Radius);
                float peak = VolcanoHeightShape(t, v.CalderaRadius, v.Radius, sphereDir, n);

                // Keep the entire caldera and crater rim at full constant inland scale so
                // coastal columnFade never tilts the rim; only fade the outer skirt.
                float skirtFade = t <= caldera
                    ? 1f
                    : 1f + (columnFade - 1f) * Smooth01(caldera, 1f, t);
                volcanoAdd += PlanetConfig.VolcanoHeightMeters(v, config.Radius) * peak * hit.Inland * skirtFade;

                // Level the underlying hillside to a constant pedestal elevation across the
                // caldera, rim, and upper flanks, blending smoothly back to surrounding terrain
                // on the lower outer apron.
                float pedRaw = t <= 0.65f
                    ? 1f
                    : 1f - Smooth01(0.65f, 1f, t);
                float ped = pedRaw * hit.Inland * skirtFade;
                if (ped > volcanoPedestalBlend)
                {
                    volcanoPedestalBlend = ped;
                    volcanoPedestalH = hit.CenterBaseHeight;
                }

                // Full influence across the entire caldera floor and rim, with smooth
                // falloff down the outer stratovolcano apron.
                float coneMask = t <= caldera
                    ? 1f
                    : MathF.Max(0f, 1f - (t - caldera) / MathF.Max(1e-4f, 1f - caldera));
                float infl = coneMask * hit.Inland;
                if (infl > volcanoInfluence)
                    volcanoInfluence = infl;
            }
        }
        float volcanoLandformFade = 1f - Smooth01(0.05f, 0.45f, volcanoInfluence);

        var craters = config.Craters;
        if (craters != null && n != null)
        {
            // Don't let impact craters dig out the caldera the lava lake sits in.
            float craterFade = 1f - Smooth01(0.08f, 0.40f, volcanoInfluence);
            if (craterFade > 0.02f)
            {
                for (int i = 0; i < craters.Length; i++)
                {
                    var c = craters[i];
                    float angR = FeatureAngularRadius(c.Radius, config.Radius);
                    if (!TryNearestFeature(n, sphereDir, angR, c.Density, 17.3f + i * 3.1f, out float t, out _))
                        continue;
                    float bowl = 1f - t;
                    height -= c.Depth * bowl * bowl * craterFade;
                    height += c.RimHeight * bowl * (1f - bowl) * 4f * craterFade;
                }
            }
        }

        var cliffs = config.Cliffs;
        // Never carve cliffs through a volcano — that shears the caldera and
        // parks the cone on the continent rim.
        if (cliffs != null && n != null && !insideVolcanoCone && land > 0.35f && land < 0.78f)
        {
            float cliffFade = 1f - Smooth01(0.02f, 0.18f, volcanoInfluence);
            if (cliffFade > 0.02f)
            {
                for (int i = 0; i < cliffs.Length; i++)
                {
                    var cl = cliffs[i];
                    // Regional coastline mask so cliffs only form along select rocky headlands (~30-35% of coasts),
                    // leaving the rest of the ocean shoreline as natural gentle beaches.
                    float regionFreq = MathF.Max(0.0006f, cl.Frequency * 0.28f) * config.Radius * 0.55f;
                    float regionNoise = n.Noise3D(
                        sphereDir.X * regionFreq - 14.3f + i * 7.1f,
                        sphereDir.Y * regionFreq + 8.9f - i * 4.3f,
                        sphereDir.Z * regionFreq - 6.2f + i * 5.7f) * 0.5f + 0.5f;
                    float regionMask = Smooth01(0.54f, 0.76f, regionNoise);
                    if (regionMask <= 0.001f) continue;

                    float freq = MathF.Max(0.001f, cl.Frequency) * config.Radius * 0.55f;
                    float n0 = n.Noise3D(
                        sphereDir.X * freq + 9.1f,
                        sphereDir.Y * freq + 3.7f,
                        sphereDir.Z * freq + 5.2f);
                    float n1 = n.Noise3D(
                        sphereDir.X * freq * 2.1f - 2.4f,
                        sphereDir.Y * freq * 2.1f + 1.3f,
                        sphereDir.Z * freq * 2.1f + 4.8f);
                    float detail = (n0 * 0.5f + 0.5f) * 0.72f + (n1 * 0.5f + 0.5f) * 0.28f;
                    detail = detail * detail;
                    float drop = 1f - Smooth01(0.42f, 0.58f, land);
                    float lip = Smooth01(0.50f, 0.64f, land) * (1f - Smooth01(0.64f, 0.78f, land));
                    float wall = cl.Strength * cl.SlopeBias * cliffFade * regionMask;
                    height -= drop * wall * (11f + detail * 3.5f);
                    height += lip * wall * (8f + detail * 4.5f);
                }
            }
        }

        // ── Landforms & Geology (all respect SampleNodeMask) ──
        bool hasContinents = config.Continents is { Length: > 0 };
        float inlandFactor = hasContinents ? Smooth01(0.46f, 0.68f, land) : 1f;
        float normAlt = biomeMap != null
            ? biomeMap.NormalizeAltitude(height)
            : Math.Clamp(height / 100f, 0f, 1f);

        // Track positive landform uplift so stacked TectonicPlates + MountainRange + Plateau
        // blend through a C1-smooth soft-cap instead of exploding into jagged vertical walls.
        float geologyUplift = 0f;

        // 1. Tectonic Plates (Voronoi plate boundaries: convergent uplift + subduction trenches)
        var plates = config.TectonicPlates;
        if (plates is { Length: > 0 })
        {
            var cell = config.GeologyCellular ?? s_fallbackCellular;
            for (int i = 0; i < plates.Length; i++)
            {
                var tp = plates[i];
                float mask = SampleNodeMask(config, tp.NodeId, sphereDir, normAlt);
                if (mask <= 0.001f) continue;

                float scale = MathF.Sqrt(Math.Clamp(tp.PlateCount, 2, 128)) * 0.65f;
                float seedOff = (tp.Seed & 1023) * 0.37f + i * 5.3f;
                var (f1, f2, hash) = cell.Sample3D(
                    sphereDir.X * scale + seedOff,
                    sphereDir.Y * scale - seedOff * 0.6f,
                    sphereDir.Z * scale + seedOff * 0.4f,
                    Math.Clamp(tp.Jitter, 0f, 1f),
                    CellularDistanceMode.Euclidean);

                float edge = MathF.Max(0f, f2 - f1);
                float beltWidth = MathF.Max(0.035f, tp.BoundaryWidth * 1.45f);
                float bRaw = 1f - Smooth01(0f, beltWidth, edge);
                // Smooth S-curve cross-section so plate margins form wide cordilleras, not thin walls.
                float boundary = bRaw * bRaw * (3f - 2f * bRaw);
                float plateBias = (CellularNoise.HashToUnitFloat(hash) - 0.5f) * 8f;
                // Convergent vs divergent boundary based on deterministic cell parity + broad noise sign.
                float polarity = n != null
                    ? n.Noise3D(sphereDir.X * scale * 0.8f + seedOff, sphereDir.Y * scale * 0.8f, sphereDir.Z * scale * 0.8f)
                    : ((hash & 1) == 0 ? 0.5f : -0.5f);
                float beltMod = n != null
                    ? 0.62f + 0.38f * (n.Noise3D(sphereDir.X * scale * 1.7f - seedOff, sphereDir.Y * scale * 1.7f, sphereDir.Z * scale * 1.7f + 4.1f) * 0.5f + 0.5f)
                    : 1f;
                float bDelta = polarity >= 0f
                    ? boundary * beltMod * tp.UpliftHeight * (0.35f + 0.65f * MathF.Min(1f, polarity * 2f))
                    : -boundary * beltMod * tp.TrenchDepth * (0.35f + 0.65f * MathF.Min(1f, -polarity * 2f));
                float totalDelta = (bDelta + plateBias * 0.35f) * mask * volcanoLandformFade
                    * PlanetConfig.ReliefScale(config.Radius);
                if (totalDelta > 0f)
                    geologyUplift += totalDelta;
                else
                    height += totalDelta;
            }
        }

        // 2. Archipelagos (ocean island chains & ring-shaped atolls)
        var archipelagos = config.Archipelagos;
        if (archipelagos is { Length: > 0 } && n != null)
        {
            for (int i = 0; i < archipelagos.Length; i++)
            {
                var ar = archipelagos[i];
                if (ar.OceanOnly && baseContinentLand > 0.58f) continue;
                float mask = SampleNodeMask(config, ar.NodeId, sphereDir, normAlt);
                if (mask <= 0.001f) continue;

                float oceanEnv = ar.OceanOnly ? (1f - Smooth01(0.46f, 0.58f, baseContinentLand)) : 1f;
                SampleArchipelagoPoint(n, config.LayoutNoiseRadius, sphereDir, ar, i, out float islandMask, out float heightProfile);
                if (heightProfile > 0.001f)
                    height += heightProfile * ar.MaxHeight * oceanEnv * mask;
            }
        }

        // 3. Mountain Ranges (warped multi-octave eroded ridged ranges with foothills)
        var mountains = config.MountainRanges;
        if (mountains is { Length: > 0 } && n != null && inlandFactor > 0.005f)
        {
            for (int i = 0; i < mountains.Length; i++)
            {
                var mr = mountains[i];
                float mask = SampleNodeMask(config, mr.NodeId, sphereDir, normAlt);
                if (mask <= 0.001f) continue;

                float ridge = SampleSingleMountainRangeRidge(n, config.Radius, sphereDir, mr, i);
                if (ridge > 0.001f)
                    geologyUplift += ridge * mr.Height * PlanetConfig.MountainReliefScale(config.Radius)
                        * inlandFactor * mask * volcanoLandformFade;
            }
        }

        // 4. Plateaus (flat-topped mesas & tablelands with smooth rims)
        var plateaus = config.Plateaus;
        if (plateaus is { Length: > 0 } && n != null && inlandFactor > 0.005f && volcanoLandformFade > 0.005f)
        {
            for (int i = 0; i < plateaus.Length; i++)
            {
                var pl = plateaus[i];
                float mask = SampleNodeMask(config, pl.NodeId, sphereDir, normAlt);
                if (mask <= 0.001f) continue;

                float freq = MathF.Max(0.0002f, pl.Frequency) * config.LayoutNoiseRadius;
                float seedOff = (pl.Seed & 1023) * 0.23f + i * 11.7f + 29.3f;
                float raw = n.Noise3D(
                    sphereDir.X * freq + seedOff,
                    sphereDir.Y * freq - seedOff * 0.5f,
                    sphereDir.Z * freq + seedOff * 0.8f) * 0.5f + 0.5f;
                float rimHalf = MathF.Max(0.075f, 0.28f / Math.Clamp(pl.RimSteepness, 0.5f, 6f));
                float pMask = Smooth01(pl.Threshold - rimHalf, pl.Threshold + rimHalf, raw);
                if (pMask > 0.001f)
                {
                    float flat = Math.Clamp(pl.TopFlatness, 0f, 1f);
                    float mesa = pMask * flat + MathF.Pow(pMask, 1.35f) * (1f - flat);
                    geologyUplift += mesa * pl.Height * PlanetConfig.ReliefScale(config.Radius)
                        * inlandFactor * mask * volcanoLandformFade;
                }
            }
        }

        if (geologyUplift > 0f)
        {
            height += SoftCapPositive(geologyUplift, config.UpliftCapMeters());
        }

        // 5. Canyons (meandering steep-walled gorges with sedimentary terrace benches)
        var canyons = config.Canyons;
        if (canyons is { Length: > 0 } && n != null && inlandFactor > 0.005f && volcanoLandformFade > 0.005f)
        {
            for (int i = 0; i < canyons.Length; i++)
            {
                var cy = canyons[i];
                float mask = SampleNodeMask(config, cy.NodeId, sphereDir, normAlt);
                if (mask <= 0.001f) continue;

                float freq = MathF.Max(0.0002f, cy.Frequency) * config.LayoutNoiseRadius;
                float seedOff = (cy.Seed & 1023) * 0.31f + i * 9.4f + 43.1f;
                float wx = sphereDir.X * freq + seedOff;
                float wy = sphereDir.Y * freq - seedOff * 0.4f;
                float wz = sphereDir.Z * freq + seedOff * 0.7f;
                if (cy.Meander > 1e-4f)
                {
                    float m = cy.Meander * 0.85f;
                    wx += n.Noise3D(wx * 0.55f + 13.1f, wy * 0.55f, wz * 0.55f) * m;
                    wy += n.Noise3D(wx * 0.55f, wy * 0.55f + 7.4f, wz * 0.55f) * m;
                    wz += n.Noise3D(wx * 0.55f, wy * 0.55f, wz * 0.55f + 19.3f) * m;
                }
                float dist = MathF.Abs(n.Noise3D(wx, wy, wz));
                float t = 1f - Smooth01(0f, MathF.Max(0.008f, cy.Width), dist);
                if (t > 0.001f)
                {
                    float wall = MathF.Pow(t, 1f / Math.Clamp(cy.WallSteepness, 0.5f, 3.5f));
                    wall = wall * wall * (3f - 2f * wall);
                    if (cy.TerraceSteps > 1 && wall > 0.01f && wall < 0.99f)
                    {
                        float stepped = MathF.Floor(wall * cy.TerraceSteps) / cy.TerraceSteps;
                        wall = wall * 0.48f + stepped * 0.52f;
                    }
                    height -= wall * cy.Depth * PlanetConfig.ReliefScale(config.Radius)
                        * inlandFactor * mask * volcanoLandformFade;
                }
            }
        }

        // 6. Sand Dunes (wind-aligned asymmetric ripples targeted to arid biomes)
        var dunes = config.SandDunes;
        if (dunes is { Length: > 0 } && n != null && inlandFactor > 0.05f)
        {
            float duneAlt = biomeMap != null ? biomeMap.NormalizeAltitude(height) : normAlt;
            BiomeBlend[]? duneBlends = null;
            for (int i = 0; i < dunes.Length; i++)
            {
                var sd = dunes[i];
                float mask = SampleNodeMask(config, sd.NodeId, sphereDir, duneAlt);
                if (mask <= 0.001f) continue;

                float biomeWeight = 1f;
                if (biomeMap != null && !string.IsNullOrWhiteSpace(sd.TargetBiome))
                {
                    duneBlends ??= biomeMap.GetBiomes(sphereDir, duneAlt);
                    biomeWeight = 0f;
                    for (int b = 0; b < duneBlends.Length && b < 4; b++)
                    {
                        if (string.Equals(duneBlends[b].Biome.Name, sd.TargetBiome, StringComparison.OrdinalIgnoreCase))
                            biomeWeight += duneBlends[b].Weight;
                    }
                    if (biomeWeight <= 0.01f) continue;
                }

                // Local tangent wind projection on the unit sphere.
                var up = MathF.Abs(sphereDir.Y) < 0.92f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
                var east = SN.Vector3.Normalize(SN.Vector3.Cross(up, sphereDir));
                var north = SN.Vector3.Cross(sphereDir, east);
                float rad = sd.WindDirectionDeg * (MathF.PI / 180f);
                var windDir = east * MathF.Cos(rad) + north * MathF.Sin(rad);
                float waveFreq = 1f / MathF.Max(0.002f, sd.Wavelength);
                float seedOff = (sd.Seed & 1023) * 0.19f + i * 6.3f;
                float crossWarp = n.Noise3D(
                    sphereDir.X * 14f + seedOff,
                    sphereDir.Y * 14f - seedOff,
                    sphereDir.Z * 14f) * 1.4f;
                float coord = SN.Vector3.Dot(sphereDir * config.Radius, windDir) * (waveFreq / MathF.Max(1f, config.Radius)) * 12f
                            + (sphereDir.X * MathF.Cos(rad) + sphereDir.Z * MathF.Sin(rad)) * waveFreq * 0.5f
                            + crossWarp;
                float f = coord - MathF.Floor(coord);
                float asym = Math.Clamp(sd.Asymmetry, 0.1f, 0.9f);
                float wave = f < asym ? (f / asym) : (1f - (f - asym) / (1f - asym));
                wave = wave * wave * (3f - 2f * wave);
                height += (wave * 2f - 1f) * sd.Amplitude * biomeWeight * inlandFactor * mask * volcanoLandformFade;
            }
        }

        // 7. Glaciers (high-latitude U-shaped glacial valleys & coastal fjords carved below sea level)
        var glaciers = config.Glaciers;
        if (glaciers is { Length: > 0 } && n != null && volcanoLandformFade > 0.005f)
        {
            float glAlt = biomeMap != null ? biomeMap.NormalizeAltitude(height) : normAlt;
            float temp = biomeMap != null ? biomeMap.GetTemperature(sphereDir, glAlt) : (1f - MathF.Abs(sphereDir.Y));
            for (int i = 0; i < glaciers.Length; i++)
            {
                var gl = glaciers[i];
                float latMask = Smooth01(gl.MinLatitude - 0.08f, gl.MinLatitude + 0.08f, MathF.Abs(sphereDir.Y));
                float coldMask = Smooth01(0.45f, 0.12f, temp);
                float climateEnv = MathF.Max(latMask, coldMask * Math.Clamp(gl.IceBias, 0f, 1f));
                if (climateEnv <= 0.01f) continue;

                float mask = SampleNodeMask(config, gl.NodeId, sphereDir, glAlt);
                if (mask <= 0.001f) continue;

                float freq = MathF.Max(0.0003f, gl.Frequency) * config.Radius;
                float seedOff = (gl.Seed & 1023) * 0.29f + i * 8.1f + 61.5f;
                float d = MathF.Abs(n.Noise3D(
                    sphereDir.X * freq + seedOff,
                    sphereDir.Y * freq - seedOff * 0.5f,
                    sphereDir.Z * freq + seedOff * 0.3f));
                float u = 1f - Smooth01(0f, MathF.Max(0.005f, gl.Width), d);
                if (u > 0.001f)
                {
                    float uValley = u * u;
                    // Coastal fjord band: carve deeper below sea level so ocean water enters fjords.
                    float coastBand = hasContinents
                        ? Smooth01(0.40f, 0.56f, land) * (1f - Smooth01(0.64f, 0.80f, land))
                        : Smooth01(0.25f, 0.0f, glAlt);
                    float carve = (gl.Depth * inlandFactor + gl.FjordCarveDepth * coastBand) * uValley * climateEnv * mask * volcanoLandformFade;
                    height -= carve;
                }
            }
        }

        // 8. Terraces (clean altitude-band step quantization applied after additive landforms)
        var terraces = config.Terraces;
        if (terraces is { Length: > 0 } && volcanoLandformFade > 0.005f)
        {
            for (int i = 0; i < terraces.Length; i++)
            {
                var tr = terraces[i];
                float strength = Math.Clamp(tr.Strength, 0f, 1f);
                if (strength <= 0.001f) continue;

                float tAlt = biomeMap != null ? biomeMap.NormalizeAltitude(height) : Math.Clamp(height / 100f, 0f, 1f);
                float band = CompiledScalarGraph.EvalHeightBand(tAlt, tr.MinAltitude, tr.MaxAltitude, 0.05f);
                if (band <= 0.001f) continue;

                float mask = SampleNodeMask(config, tr.NodeId, sphereDir, tAlt);
                if (mask <= 0.001f) continue;

                int steps = Math.Clamp(tr.StepCount, 2, 64);
                float span = MathF.Max(0.05f, tr.MaxAltitude - tr.MinAltitude);
                float localU = Math.Clamp((tAlt - tr.MinAltitude) / span, 0f, 1f);
                float s = localU * steps;
                float fl = MathF.Floor(s);
                float fr = s - fl;
                float sharp = Math.Clamp(tr.Sharpness, 0f, 0.99f);
                float rs = sharp * 0.5f;
                float re = 1f - rs;
                float qFr = re > rs + 1e-4f ? Smooth01(rs, re, fr) : (fr >= 0.5f ? 1f : 0f);
                float quantU = (fl + qFr) / steps;
                float deltaAlt = (quantU - localU) * span;
                float heightScale = biomeMap != null
                    ? (config.AltitudeMaxHeight > 1.001f ? config.AltitudeMaxHeight : 50f)
                    : 100f;
                height += deltaAlt * heightScale * strength * band * mask * volcanoLandformFade;
            }
        }

        // ── CoralReef shelf raise & Geyser travertine rims ──
        var reefs = config.CoralReefs;
        if (reefs is { Length: > 0 } && n != null)
        {
            float oceanFillH = PlanetWaterSampler.GetOceanFillRadius(config) - config.Radius;
            float depthBelowOcean = oceanFillH - height;
            if (depthBelowOcean > 0.25f)
            {
                for (int i = 0; i < reefs.Length; i++)
                {
                    var rf = reefs[i];
                    float minD = MathF.Max(0.25f, rf.MinDepth);
                    float maxD = MathF.Max(minD + 1f, rf.MaxDepth);
                    if (depthBelowOcean < minD * 0.5f || depthBelowOcean > maxD * 1.35f)
                        continue;
                    float depthW = Smooth01(minD * 0.5f, minD, depthBelowOcean)
                                 * (1f - Smooth01(maxD, maxD * 1.35f, depthBelowOcean));
                    if (depthW <= 0.001f) continue;

                    float mask = SampleNodeMask(config, rf.NodeId, sphereDir, 0f);
                    if (mask <= 0.001f) continue;

                    float sOff = (rf.Seed & 1023) * 0.37f + i * 19.1f;
                    float patch = n.Noise3D(sphereDir.X * 18f + sOff, sphereDir.Y * 18f, sphereDir.Z * 18f) * 0.5f + 0.5f;
                    float reefW = Smooth01(0.35f, 0.78f, patch) * depthW * mask;
                    height += MathF.Max(0f, rf.ShelfRaise) * reefW;
                }
            }
        }

        var geysers = config.Geysers;
        if (geysers is { Length: > 0 } && n != null && land > 0.45f)
        {
            for (int i = 0; i < geysers.Length; i++)
            {
                var gy = geysers[i];
                float mask = SampleNodeMask(config, gy.NodeId, sphereDir,
                    biomeMap != null ? biomeMap.NormalizeAltitude(height) : 0.5f);
                if (mask <= 0.001f) continue;
                if (!MatchesTargetBiome(gy.TargetBiome, sphereDir, biomeMap)) continue;

                var dirs = GetGeyserAnchors(config, gy, i);
                float basinAng = Math.Clamp(gy.BasinRadius, 0.002f, 0.12f);
                float rimOuter = basinAng * 2.1f;
                for (int k = 0; k < dirs.Length; k++)
                {
                    float dot = Math.Clamp(SN.Vector3.Dot(sphereDir, dirs[k]), -1f, 1f);
                    float ang = MathF.Acos(dot);
                    if (ang >= rimOuter) continue;
                    // Subtle travertine rim mound peaking around 1.25 * BasinRadius
                    float rimT = (ang - basinAng * 0.85f) / MathF.Max(1e-4f, basinAng * 0.65f);
                    if (rimT > 0f && rimT < 2f)
                    {
                        float rim = MathF.Sin(Math.Clamp(rimT * 0.5f, 0f, 1f) * MathF.PI);
                        height += rim * rim * 1.4f * mask;
                    }
                }
            }
        }

        // ──  SnowDrift wind-sculpted accumulation ──
        var snowDrifts = config.SnowDrifts;
        if (snowDrifts is { Length: > 0 } && n != null)
        {
            float sAlt = biomeMap != null ? biomeMap.NormalizeAltitude(height) : Math.Clamp(height / 100f, 0f, 1f);
            for (int i = 0; i < snowDrifts.Length; i++)
            {
                var sd = snowDrifts[i];
                if (sd.DriftDepth <= 0.01f) continue;
                float altW = Smooth01(sd.SnowLineAltitude - 0.06f, sd.SnowLineAltitude + 0.06f, sAlt);
                if (altW <= 0.001f) continue;

                // Estimate local slope proxy from geology noise gradient so steep cliffs shed snow
                float eps = 0.004f;
                float n0 = n.Noise3D(sphereDir.X * 12f, sphereDir.Y * 12f, sphereDir.Z * 12f);
                float nx = n.Noise3D((sphereDir.X + eps) * 12f, sphereDir.Y * 12f, sphereDir.Z * 12f);
                float slopeDeg = MathF.Min(85f, MathF.Abs(nx - n0) / eps * 22f);
                float slopeW = 1f - Smooth01(sd.MaxSlopeDeg * 0.65f, MathF.Max(sd.MaxSlopeDeg, 5f), slopeDeg);
                if (slopeW <= 0.001f) continue;

                float rad = sd.WindDirectionDeg * (MathF.PI / 180f);
                float freq = MathF.Max(0.001f, sd.Frequency) * config.Radius;
                float sOff = (sd.Seed & 1023) * 0.43f + i * 11.7f;
                float wx = sphereDir.X * MathF.Cos(rad) + sphereDir.Z * MathF.Sin(rad);
                float wy = sphereDir.Y;
                float wz = -sphereDir.X * MathF.Sin(rad) + sphereDir.Z * MathF.Cos(rad);
                float driftN = n.Noise3D(wx * freq * 0.45f + sOff, wy * freq * 0.8f, wz * freq * 1.4f) * 0.5f + 0.5f;
                height += driftN * sd.DriftDepth * altW * slopeW * volcanoLandformFade;
            }
        }

        if (volcanoPedestalBlend > 0f)
            height += (volcanoPedestalH - height) * volcanoPedestalBlend;
        if (volcanoAdd != 0f)
            height += volcanoAdd;

        return height;
    }

    /// <summary>
    /// Last height step. One constant elevation across each building footprint so
    /// hills, ice, and wetland dips cannot leave the foundation on a slope.
    /// </summary>
    public static float ApplyLandmarkPad(PlanetConfig config, SN.Vector3 sphereDir, float height)
    {
        if (s_landmarkPadDepth != 0)
            return height;
        var pois = config.LandmarkPois;
        if (pois is not { Length: > 0 } || config.GeologyNoise == null)
            return height;
        if (sphereDir.LengthSquared() < 1e-12f)
            return height;
        sphereDir = SN.Vector3.Normalize(sphereDir);

        float invR = 1f / MathF.Max(1f, config.Radius);
        for (int i = 0; i < pois.Length; i++)
        {
            var poi = pois[i];
            if (poi.FlattenRadius <= 0.5f) continue;
            var anchors = GetLandmarkPoiAnchors(config, poi, i);
            float flatAng = Math.Clamp(poi.FlattenRadius * invR, 0.006f, 0.45f);
            float outerAng = flatAng * 1.35f;
            for (int k = 0; k < anchors.Length; k++)
            {
                float dot = Math.Clamp(SN.Vector3.Dot(sphereDir, anchors[k]), -1f, 1f);
                float ang = MathF.Acos(dot);
                if (ang >= outerAng) continue;

                float padH = height;
                var pads = config.LandmarkPadHeights;
                if (pads != null && i < pads.Length && pads[i] != null && k < pads[i].Length)
                    padH = pads[i][k];
                float padW = ang <= flatAng ? 1f : 1f - Smooth01(flatAng, outerAng, ang);
                height = height + (padH - height) * padW;
            }
        }
        return height;
    }

    /// <summary>
    /// Flatten terrain smoothly toward each active streamed landmark's level pad elevation.
    /// Used by chunk meshing, stand queries, and density sampling so every streamed building
    /// (including large-planet cell POIs) sits on flat ground without requiring a surface re-bake.
    /// </summary>
    public static float ApplyRuntimeLandmarkPads(PlanetConfig config, SN.Vector3 sphereDir, float height)
    {
        var pads = config.RuntimeLandmarkPads;
        if (pads.Length == 0)
            return height;
        for (int i = 0; i < pads.Length; i++)
        {
            ref readonly var pad = ref pads[i];
            float dot = SN.Vector3.Dot(sphereDir, pad.Dir);
            if (dot <= pad.CosOuter)
                continue;
            float ang = MathF.Acos(Math.Clamp(dot, -1f, 1f));
            if (ang >= pad.OuterAng)
                continue;
            float w = ang <= pad.FlatAng ? 1f : 1f - Smooth01(pad.FlatAng, pad.OuterAng, ang);
            height += (pad.PadHeight - height) * w;
        }
        return height;
    }

    /// <summary>
    /// True when <paramref name="sphereDir"/> lies inside or within <paramref name="extraMarginMeters"/>
    /// of any active runtime building pad or baked landmark flatten pad. Used to keep streams,
    /// rivers, and waterfalls from generating across building yards and pad ramps.
    /// </summary>
    public static bool InsideLandmarkPadZone(PlanetConfig config, SN.Vector3 sphereDir, float extraMarginMeters = 24f)
    {
        float invR = 1f / MathF.Max(1f, config.Radius);
        float marginAng = MathF.Max(0f, extraMarginMeters) * invR;

        var runtimePads = config.RuntimeLandmarkPads;
        for (int i = 0; i < runtimePads.Length; i++)
        {
            ref readonly var pad = ref runtimePads[i];
            float limitAng = pad.OuterAng + marginAng;
            float cosLimit = MathF.Cos(MathF.Min(MathF.PI, limitAng));
            if (SN.Vector3.Dot(sphereDir, pad.Dir) >= cosLimit)
                return true;
        }

        var pois = config.LandmarkPois;
        if (pois is { Length: > 0 } && config.GeologyNoise != null)
        {
            for (int i = 0; i < pois.Length; i++)
            {
                var poi = pois[i];
                if (poi.FlattenRadius <= 0.5f) continue;
                float flatAng = Math.Clamp(poi.FlattenRadius * invR, 0.006f, 0.45f);
                float limitAng = flatAng * 1.35f + marginAng;
                float cosLimit = MathF.Cos(MathF.Min(MathF.PI, limitAng));
                var anchors = GetLandmarkPoiAnchors(config, poi, i);
                for (int k = 0; k < anchors.Length; k++)
                {
                    if (SN.Vector3.Dot(sphereDir, anchors[k]) >= cosLimit)
                        return true;
                }
            }
        }
        return false;
    }

    static bool MatchesTargetBiome(string? targetBiome, SN.Vector3 sphereDir, BiomeMap? biomeMap)
    {
        if (string.IsNullOrWhiteSpace(targetBiome) || biomeMap == null)
            return true;
        var blends = biomeMap.GetBiomes(sphereDir);
        for (int b = 0; b < blends.Length; b++)
        {
            if (blends[b].Weight > 0.2f
                && string.Equals(blends[b].Biome.Name, targetBiome, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Samples lava-river intensity in [0, 1] across all compiled <see cref="PlanetConfig.LavaRivers"/>.
    /// Thread-safe and allocation-free. Used by water carving, surface sampling, and vegetation clearing.
    /// </summary>
    public static float SampleLavaRiverMask(
        PlanetConfig config,
        SN.Vector3 sphereDir,
        BiomeMap? biomeMap,
        float widthMultiplier = 1f)
        => SampleLavaRiverMask(config, sphereDir, biomeMap, out _, out _, widthMultiplier);

    public static float SampleLavaRiverMask(
        PlanetConfig config,
        SN.Vector3 sphereDir,
        BiomeMap? biomeMap,
        out float depth,
        out string targetBiome,
        float widthMultiplier = 1f)
    {
        depth = 0f;
        targetBiome = "Volcanic";
        var rivers = config.LavaRivers;
        var n = config.GeologyNoise;
        if (rivers is not { Length: > 0 } || n == null || sphereDir.LengthSquared() < 1e-12f)
            return 0f;

        sphereDir = SN.Vector3.Normalize(sphereDir);
        float best = 0f;
        for (int i = 0; i < rivers.Length; i++)
        {
            var lr = rivers[i];
            float mask = SampleNodeMask(config, lr.NodeId, sphereDir, 0.5f);
            if (mask <= 0.001f) continue;

            float biomeW = 1f;
            if (!string.IsNullOrWhiteSpace(lr.TargetBiome) && biomeMap != null)
            {
                var blends = biomeMap.GetBiomes(sphereDir);
                float w = 0f;
                for (int b = 0; b < blends.Length; b++)
                {
                    if (string.Equals(blends[b].Biome.Name, lr.TargetBiome, StringComparison.OrdinalIgnoreCase))
                        w += blends[b].Weight;
                }
                biomeW = Math.Clamp(w * 1.5f, 0f, 1f);
                if (biomeW <= 0.01f) continue;
            }

            float freq = MathF.Max(0.0002f, lr.Frequency) * config.Radius;
            float sOff = (lr.Seed & 1023) * 0.31f + i * 29.3f;
            float n1 = n.Noise3D(sphereDir.X * freq + sOff, sphereDir.Y * freq, sphereDir.Z * freq);
            float n2 = n.Noise3D(sphereDir.X * freq * 1.85f + 31.4f + sOff, sphereDir.Y * freq * 1.85f + 17.2f, sphereDir.Z * freq * 1.85f);
            float n3 = n.Noise3D(sphereDir.X * freq * 0.41f + 7.3f + sOff, sphereDir.Y * freq * 0.41f + 21.9f, sphereDir.Z * freq * 0.41f + 13.6f);
            float line = MathF.Abs(n1 + n2 * Math.Clamp(lr.Meander, 0f, 2f) * 0.65f + n3 * 0.35f);
            float widthMul = MathF.Max(0.1f, widthMultiplier);
            // Width is a noise threshold. The summed channel noise changes about
            // three times faster than one octave, so the authored 0.018 river
            // measured only ~3 m across and the mesh lost the inland channel.
            float metersPerNoise = 1f / MathF.Max(0.0002f, lr.Frequency);
            float authoredHalfM = lr.Width * metersPerNoise / 3f;
            float halfWidthM = MathF.Max(authoredHalfM, 7f);
            float wEff = MathF.Max(0.004f, halfWidthM * 3f * lr.Frequency * widthMul);
            float m = (1f - Math.Clamp(line / wEff, 0f, 1f)) * mask * biomeW;
            if (m > best)
            {
                best = m;
                depth = lr.Depth;
                targetBiome = string.IsNullOrWhiteSpace(lr.TargetBiome) ? "Volcanic" : lr.TargetBiome;
            }
        }
        return best;
    }

    /// <summary>
    /// Samples forest/biome clearing suppression mask in [0, 1] across <see cref="PlanetConfig.Clearings"/>.
    /// Thread-safe and allocation-free.
    /// </summary>
    public static float SampleClearingMask(
        PlanetConfig config,
        SN.Vector3 sphereDir,
        BiomeMap? biomeMap,
        out bool keepGrass)
    {
        keepGrass = true;
        var clearings = config.Clearings;
        var n = config.GeologyNoise;
        if (clearings is not { Length: > 0 } || n == null || sphereDir.LengthSquared() < 1e-12f)
            return 0f;

        sphereDir = SN.Vector3.Normalize(sphereDir);
        float best = 0f;
        for (int i = 0; i < clearings.Length; i++)
        {
            var cl = clearings[i];
            float mask = SampleNodeMask(config, cl.NodeId, sphereDir, 0.5f);
            if (mask <= 0.001f) continue;

            float biomeW = 1f;
            if (!string.IsNullOrWhiteSpace(cl.TargetBiome) && biomeMap != null)
            {
                var blends = biomeMap.GetBiomes(sphereDir);
                float w = 0f;
                for (int b = 0; b < blends.Length; b++)
                {
                    if (string.Equals(blends[b].Biome.Name, cl.TargetBiome, StringComparison.OrdinalIgnoreCase))
                        w += blends[b].Weight;
                }
                biomeW = Math.Clamp(w * 1.5f, 0f, 1f);
                if (biomeW <= 0.01f) continue;
            }

            float freq = MathF.Max(0.0005f, cl.Frequency) * config.Radius;
            float sOff = (cl.Seed & 1023) * 0.41f + i * 37.7f;
            float v = n.Noise3D(sphereDir.X * freq + sOff, sphereDir.Y * freq - sOff * 0.5f, sphereDir.Z * freq) * 0.5f + 0.5f;
            float thresh = 1f - Math.Clamp(cl.ClearingSize, 0.05f, 0.92f);
            float soft = MathF.Max(0.01f, cl.EdgeSoftness);
            float m = Smooth01(thresh - soft, thresh + soft, v) * mask * biomeW;
            if (m > best)
            {
                best = m;
                keepGrass = cl.KeepGrass;
            }
        }
        return best;
    }

    /// <summary>Deterministic sphere directions for a <see cref="GeyserRecipe"/>.</summary>
    public static SN.Vector3[] GetGeyserAnchors(PlanetConfig config, GeyserRecipe gy, int index = 0)
    {
        var n = config.GeologyNoise;
        if (n == null) return Array.Empty<SN.Vector3>();
        int count = Math.Clamp((int)MathF.Round(gy.Density * 42f), 2, 48);
        float offset = (gy.Seed & 1023) * 0.19f + 211.3f + index * 17.9f;
        return FeatureDirs(n, count, offset);
    }

    /// <summary>Deterministic sphere directions for a <see cref="WaterfallSpringRecipe"/>.</summary>
    public static SN.Vector3[] GetWaterfallSpringAnchors(PlanetConfig config, WaterfallSpringRecipe ws, int index = 0)
    {
        int count = Math.Clamp((int)MathF.Round(ws.SpringDensity * 36f), 2, 40);
        float offset = (ws.Seed & 1023) * 0.23f + 317.7f + index * 23.1f;
        var n = config.GeologyNoise;
        if (n == null)
            n = new SimplexNoise((config.Seed ^ ws.Seed) + 11000 + index);
        return FeatureDirs(n, count, offset);
    }

    /// <summary>Deterministic sphere directions for a <see cref="LandmarkPoiRecipe"/>.</summary>
    public static SN.Vector3[] GetLandmarkPoiAnchors(PlanetConfig config, LandmarkPoiRecipe poi, int index = 0)
    {
        var n = config.GeologyNoise;
        if (n == null) return Array.Empty<SN.Vector3>();
        int count = Math.Clamp(poi.MaxCount, 1, 64);
        float offset = (poi.Seed & 1023) * 0.29f + 419.1f + index * 31.3f;
        if (config.Continents is not { Length: > 0 })
            return FeatureDirs(n, count, offset);
        float minSpacingAng = Math.Clamp(poi.MinSpacing / MathF.Max(1f, config.Radius), 0f, 0.35f);
        return InlandLandmarkScatter(config, n, count, offset, minSpacingAng);
    }

    /// <summary>
    /// 1 inside a landmark building footprint, 0 outside. Used to hide grass and
    /// to match the interior terrain carve.
    /// </summary>
    public static float SampleLandmarkFootprint(PlanetConfig config, SN.Vector3 sphereDir)
    {
        var pois = config.LandmarkPois;
        if (pois is not { Length: > 0 } || config.GeologyNoise == null)
            return 0f;
        if (sphereDir.LengthSquared() < 1e-12f)
            return 0f;
        sphereDir = SN.Vector3.Normalize(sphereDir);
        float invR = 1f / MathF.Max(1f, config.Radius);
        float best = 0f;
        for (int i = 0; i < pois.Length; i++)
        {
            var poi = pois[i];
            if (poi.FlattenRadius <= 0.5f) continue;
            float flatAng = Math.Clamp(poi.FlattenRadius * invR * 0.55f, 0.003f, 0.02f);
            var anchors = GetLandmarkPoiAnchors(config, poi, i);
            for (int k = 0; k < anchors.Length; k++)
            {
                float dot = Math.Clamp(SN.Vector3.Dot(sphereDir, anchors[k]), -1f, 1f);
                float ang = MathF.Acos(dot);
                if (ang >= flatAng) continue;
                float m = 1f - Smooth01(flatAng * 0.82f, flatAng, ang);
                if (m > best) best = m;
            }
        }
        var runtimePads = config.RuntimeLandmarkPads;
        for (int i = 0; i < runtimePads.Length; i++)
        {
            ref readonly var pad = ref runtimePads[i];
            float dot = SN.Vector3.Dot(sphereDir, pad.Dir);
            if (dot <= pad.CosOuter) continue;
            float ang = MathF.Acos(Math.Clamp(dot, -1f, 1f));
            float clearAng = pad.FlatAng * 0.65f;
            if (ang >= clearAng) continue;
            float m = 1f - Smooth01(clearAng * 0.82f, clearAng, ang);
            if (m > best) best = m;
        }
        return best;
    }

    /// <summary>
    /// Samples foundation elevation for every landmark anchor (without pad flatten) and
    /// stores it on <see cref="PlanetConfig.LandmarkPadHeights"/> for the cubemap bake.
    /// </summary>
    public static void EnsureLandmarkPadHeights(
        PlanetConfig config,
        BiomeMap biomeMap,
        FractalNoise[] biomeNoises,
        FractalNoise? erosionNoise,
        FractalNoise? ridgeNoise,
        FractalNoise? basinNoise)
    {
        var pois = config.LandmarkPois;
        if (pois is not { Length: > 0 } || config.GeologyNoise == null)
        {
            config.LandmarkPadHeights = null;
            return;
        }

        var pads = new float[pois.Length][];
        s_landmarkPadDepth++;
        try
        {
            for (int i = 0; i < pois.Length; i++)
            {
                var anchors = GetLandmarkPoiAnchors(config, pois[i], i);
                var row = new float[anchors.Length];
                for (int k = 0; k < anchors.Length; k++)
                {
                    row[k] = SampleHeight(
                        config, biomeMap, biomeNoises, erosionNoise, ridgeNoise, basinNoise, anchors[k]);
                }
                pads[i] = row;
            }
        }
        finally
        {
            s_landmarkPadDepth--;
        }
        config.LandmarkPadHeights = pads;
    }

    /// <summary>Samples geyser basin depression mask in [0, 1] and pool depth.</summary>
    public static float SampleGeyserPoolMask(
        PlanetConfig config,
        SN.Vector3 sphereDir,
        BiomeMap? biomeMap,
        out float poolDepth)
    {
        poolDepth = 0f;
        var geysers = config.Geysers;
        if (geysers is not { Length: > 0 } || config.GeologyNoise == null)
            return 0f;

        float best = 0f;
        for (int i = 0; i < geysers.Length; i++)
        {
            var gy = geysers[i];
            float mask = SampleNodeMask(config, gy.NodeId, sphereDir, 0.5f);
            if (mask <= 0.001f) continue;
            if (!MatchesTargetBiome(gy.TargetBiome, sphereDir, biomeMap)) continue;

            var dirs = GetGeyserAnchors(config, gy, i);
            float rAng = Math.Clamp(gy.BasinRadius, 0.002f, 0.12f);
            for (int k = 0; k < dirs.Length; k++)
            {
                float dot = Math.Clamp(SN.Vector3.Dot(sphereDir, dirs[k]), -1f, 1f);
                float ang = MathF.Acos(dot);
                if (ang >= rAng) continue;
                float m = (1f - Smooth01(rAng * 0.25f, rAng, ang)) * mask;
                if (m > best)
                {
                    best = m;
                    poolDepth = gy.PoolDepth;
                }
            }
        }
        return best;
    }

    /// <summary>Samples waterfall spring plunge-pool & channel mask in [0, 1].</summary>
    public static float SampleWaterfallSpringMask(
        PlanetConfig config,
        SN.Vector3 sphereDir,
        float normalizedAlt,
        out float plungeDepth)
    {
        plungeDepth = 0f;
        var springs = config.WaterfallSprings;
        if (springs is not { Length: > 0 } || config.GeologyNoise == null)
            return 0f;

        float best = 0f;
        for (int i = 0; i < springs.Length; i++)
        {
            var ws = springs[i];
            float altEnv = Smooth01(ws.MinAltitude - 0.12f, ws.MinAltitude + 0.04f, normalizedAlt);
            if (altEnv <= 0.001f) continue;
            float mask = SampleNodeMask(config, ws.NodeId, sphereDir, normalizedAlt);
            if (mask <= 0.001f) continue;

            var dirs = GetWaterfallSpringAnchors(config, ws, i);
            float rAng = Math.Clamp(ws.ChannelWidth, 0.003f, 0.10f);
            for (int k = 0; k < dirs.Length; k++)
            {
                float dot = Math.Clamp(SN.Vector3.Dot(sphereDir, dirs[k]), -1f, 1f);
                float ang = MathF.Acos(dot);
                if (ang >= rAng) continue;
                float m = (1f - Smooth01(rAng * 0.2f, rAng, ang)) * altEnv * mask;
                if (m > best)
                {
                    best = m;
                    plungeDepth = ws.PlungePoolDepth;
                }
            }
        }
        return best;
    }

    /// <summary>
    /// Samples peak mountain-range ridge intensity in [0, 1] for orographic rain shadow in <see cref="BiomeMap"/>.
    /// Thread-safe and allocation-free.
    /// </summary>
    public static float SampleMountainRangeRidgeMask(PlanetConfig config, SN.Vector3 sphereDir)
    {
        var mountains = config.MountainRanges;
        var n = config.GeologyNoise;
        if (mountains is not { Length: > 0 } || n == null)
            return 0f;
        if (sphereDir.LengthSquared() < 1e-12f)
            return 0f;
        sphereDir = SN.Vector3.Normalize(sphereDir);

        float best = 0f;
        for (int i = 0; i < mountains.Length; i++)
        {
            var mr = mountains[i];
            float mask = SampleNodeMask(config, mr.NodeId, sphereDir, 0.5f);
            if (mask <= 0.001f) continue;
            float r = SampleSingleMountainRangeRidge(n, config.LayoutNoiseRadius, sphereDir, mr, i) * mask;
            if (r > best) best = r;
        }
        return Math.Clamp(best, 0f, 1f);
    }

    static float SampleSingleMountainRangeRidge(
        SimplexNoise n, float planetRadius, SN.Vector3 dir, MountainRangeRecipe mr, int index)
    {
        // Layout radius keeps range width tied to the continent layout on large planets.
        float layoutRadius = MathF.Min(MathF.Max(1f, planetRadius), PlanetConfig.ReferenceRadius);
        float freq = MathF.Max(0.0001f, mr.Frequency) * layoutRadius;
        float seedOff = (mr.Seed & 1023) * 0.27f + index * 13.3f + 5.7f;
        float wx = dir.X * freq + seedOff;
        float wy = dir.Y * freq - seedOff * 0.6f;
        float wz = dir.Z * freq + seedOff * 0.4f;

        if (mr.WarpStrength > 1e-4f)
        {
            float ws = mr.WarpStrength * 1.45f;
            float ox = n.Noise3D(wx * 0.36f + 5.2f, wy * 0.36f, wz * 0.36f) * ws;
            float oy = n.Noise3D(wx * 0.36f, wy * 0.36f + 9.1f, wz * 0.36f) * ws;
            float oz = n.Noise3D(wx * 0.36f, wy * 0.36f, wz * 0.36f + 3.7f) * ws;
            wx += ox; wy += oy; wz += oz;
        }

        // Broad cordillera envelope. Lower frequency than the ridge field so a range
        // has a wide massif, foothills, and a sinuous crest rather than a thin wall.
        float beltNoise = n.Noise3D(wx * 0.32f - 3.7f, wy * 0.32f + 2.1f, wz * 0.32f - 1.9f);
        float beltRidge = SoftRidge(beltNoise, 0.038f);
        float belt = Smooth01(0.16f, 0.78f, beltRidge);
        if (belt <= 0.001f)
            return 0f;

        // Range strength varies along the belt: some stretches are major cordillera,
        // others fall back to hills so every crest is not the same size.
        float province = n.Noise3D(wx * 0.10f + 17.2f, wy * 0.10f - 4.4f, wz * 0.10f + 8.1f) * 0.5f + 0.5f;
        float rangeStrength = Smooth01(0.28f, 0.80f, province);

        // Only some crests become the tall summits. Neighbor peaks stay lower.
        float summitWide = n.Noise3D(wx * 0.48f - 9.3f, wy * 0.48f + 6.6f, wz * 0.48f - 2.8f) * 0.5f + 0.5f;
        float summitFine = n.Noise3D(wx * 1.05f + 3.4f, wy * 1.05f - 7.1f, wz * 1.05f + 5.5f) * 0.5f + 0.5f;
        float summit = Smooth01(0.34f, 0.84f, summitWide * 0.62f + summitFine * 0.38f);

        // Eroded ridged multifractal. Fine octaves stay gated by the parent ridge so
        // spurs sharpen the crest while valley floors stay open.
        int oct = Math.Clamp(mr.RidgeCount, 2, 6);
        float sum = 0f, amp = 1f, norm = 0f, fMul = 1f;
        float weight = 1f;
        for (int o = 0; o < oct; o++)
        {
            float k = 0.016f + o * 0.007f;
            float r = SoftRidge(n.Noise3D(wx * fMul, wy * fMul, wz * fMul), k);
            float shaped = r * (0.42f + 0.58f * r);
            float contrib = shaped * weight;
            sum += contrib * amp;
            norm += amp;
            weight = Math.Clamp(shaped * 1.55f + 0.08f, 0.12f, 1f);
            amp *= 0.52f;
            fMul *= 2.05f;
        }
        float multifractal = norm > 1e-6f ? Math.Clamp(sum / norm, 0f, 1f) : 0f;

        // Extra spur and gully octaves. These stay in ridge space so the baked
        // silhouette has buttresses and cuts, not a smooth slab between crests.
        float spur = SoftRidge(n.Noise3D(wx * 3.15f + 2.4f, wy * 3.15f - 1.7f, wz * 3.15f + 6.2f), 0.020f);
        float gully = SoftRidge(n.Noise3D(wx * 5.4f - 5.6f, wy * 5.4f + 3.3f, wz * 5.4f - 2.1f), 0.016f);
        multifractal = Math.Clamp(multifractal * 0.86f + spur * 0.14f, 0f, 1f);

        // Cross-range drainage cuts V-shaped valleys between the main ridges.
        float drain = SoftRidge(n.Noise3D(wx * 1.55f + 11.4f, wy * 1.55f - 4.8f, wz * 1.55f + 2.6f), 0.022f);
        float valley = Smooth01(0.28f, 0.82f, 1f - drain) * belt;
        valley = Math.Clamp(valley + (1f - gully) * belt * 0.18f, 0f, 1f);

        float foothill = Smooth01(0.04f, 0.52f, belt) * (0.08f + 0.14f * rangeStrength);
        float hillShape = MathF.Pow(multifractal, 0.78f) * belt;
        float hills = hillShape * (0.16f + 0.28f * (1f - rangeStrength) + 0.10f * province);

        float effSharp = 1.05f + (Math.Clamp(mr.Sharpness, 0.5f, 4.5f) - 0.5f) * 0.48f;
        float peaks = MathF.Pow(multifractal, effSharp) * belt;
        // Lesser ridges keep a modest alpine rise. Selected summits reach the full height.
        float alpine = peaks * (0.34f + 0.66f * summit) * (0.22f + 0.78f * rangeStrength);
        float h = foothill + hills + alpine * 0.96f;
        h *= 1f - valley * 0.30f * (1f - alpine * 0.65f);
        return Math.Clamp(h, 0f, 1f);
    }

    static void SampleArchipelagoPoint(
        SimplexNoise n, float planetRadius, SN.Vector3 dir, ArchipelagoRecipe ar, int index,
        out float islandMask, out float heightProfile)
    {
        float freq = MathF.Max(0.0004f, ar.IslandScale) * planetRadius;
        float seedOff = (ar.Seed & 1023) * 0.41f + index * 17.9f + 23.1f;
        // Macro cluster envelope groups islands into chains rather than uniform polka dots.
        float cluster = n.Noise3D(
            dir.X * freq * 0.30f + seedOff,
            dir.Y * freq * 0.30f - seedOff,
            dir.Z * freq * 0.30f) * 0.5f + 0.5f;
        float raw = n.Noise3D(
            dir.X * freq + seedOff * 1.3f,
            dir.Y * freq + seedOff * 0.5f,
            dir.Z * freq - seedOff * 0.7f) * 0.5f + 0.5f;
        float combined = raw * (0.64f + 0.36f * cluster);
        float thresh = 1f - Math.Clamp(ar.Density, 0.05f, 0.95f) * 0.62f;

        // Broad coastal shelf/beach transition and smooth rounded island dome (no traffic cones).
        islandMask = Smooth01(thresh - 0.09f, thresh + 0.24f, combined);
        if (islandMask <= 0.001f)
        {
            heightProfile = 0f;
            return;
        }

        float dome = islandMask * (1.34f - 0.34f * islandMask);
        float hillN = n.Noise3D(
            dir.X * freq * 1.85f - seedOff * 0.4f,
            dir.Y * freq * 1.85f + seedOff * 0.9f,
            dir.Z * freq * 1.85f + seedOff * 0.2f) * 0.5f + 0.5f;
        heightProfile = dome * (0.76f + 0.24f * hillN);

        float atoll = Math.Clamp(ar.AtollRingBias, 0f, 1f);
        if (atoll > 0.01f && islandMask > 0.50f)
        {
            float lagoon = Smooth01(0.54f, 0.90f, islandMask);
            heightProfile *= (1f - lagoon * atoll * 0.72f);
            // Depress lagoon landMask slightly so ocean water fills the atoll ring interior.
            islandMask = Math.Clamp(islandMask - lagoon * atoll * 0.42f, 0f, 1f);
        }
    }

    static float SoftRidge(float v, float k)
    {
        float top = MathF.Sqrt(k);
        float d = MathF.Sqrt(v * v + k) - top;
        float inv = 1f / MathF.Max(1e-4f, 1f - top);
        return Math.Clamp(1f - d * inv, 0f, 1f);
    }

    static float SoftCapPositive(float x, float cap)
    {
        if (cap <= 1e-4f) return x;
        float knee = cap * 0.62f;
        if (x <= knee) return x;
        float excess = x - knee;
        float headroom = cap - knee;
        return knee + headroom * excess / (headroom + excess);
    }

    static float SampleBaseContinentLand(PlanetConfig config, SN.Vector3 sphereDir, SimplexNoise? noise)
    {
        var continents = config.Continents;
        if (continents == null || continents.Length == 0)
            return 1f;

        noise ??= config.GeologyNoise;
        if (noise == null)
            return 1f;

        float land = 0f;
        for (int i = 0; i < continents.Length; i++)
        {
            var c = continents[i];
            float freq = MathF.Max(0.0002f, c.Frequency) * config.LayoutNoiseRadius;
            float ox = i * 13.7f;
            float v = noise.Noise3D(
                sphereDir.X * freq + ox,
                sphereDir.Y * freq + ox * 0.4f,
                sphereDir.Z * freq) * 0.5f + 0.5f;
            float t = Math.Clamp(c.Threshold, 0.05f, 0.95f);
            float mask = Smooth01(t - 0.04f, t + 0.04f, v) * Math.Clamp(c.Strength, 0f, 2f);
            if (mask > land) land = mask;
        }
        return Math.Clamp(land, 0f, 1f);
    }

    public static float SampleContinentLand(PlanetConfig config, SN.Vector3 sphereDir, SimplexNoise? noise = null)
    {
        float land = SampleBaseContinentLand(config, sphereDir, noise);

        var archipelagos = config.Archipelagos;
        if (archipelagos is { Length: > 0 })
        {
            noise ??= config.GeologyNoise;
            if (noise != null)
            {
                for (int i = 0; i < archipelagos.Length; i++)
                {
                    var ar = archipelagos[i];
                    if (ar.OceanOnly && land > 0.58f) continue;
                    float nodeMask = SampleNodeMask(config, ar.NodeId, sphereDir, 0f);
                    if (nodeMask <= 0.001f) continue;

                    SampleArchipelagoPoint(noise, config.LayoutNoiseRadius, sphereDir, ar, i, out float islMask, out _);
                    float archLand = islMask * 0.72f * nodeMask;
                    if (archLand > land) land = archLand;
                }
            }
        }

        return Math.Clamp(land, 0f, 1f);
    }

    /// <summary>
    /// True ocean basin and submerged coastal shelf up to the continent ramp
    /// (<c>Smooth01(0.50, 0.57, land)</c>) and coastal cliff base (<c>drop</c> up to 0.58).
    /// Inland continent depressions (<c>land &gt; 0.56</c>) stay dry.
    /// </summary>
    public static bool IsOceanBasinColumn(PlanetConfig config, SN.Vector3 sphereDir)
    {
        if (config.Continents is not { Length: > 0 })
            return true;
        return SampleContinentLand(config, sphereDir) <= 0.56f;
    }

    /// <summary>
    /// 0–1 if this column is inside a volcano caldera bowl (not the outer cone).
    /// </summary>
    public static float SampleMagmaBowl(PlanetConfig config, SN.Vector3 sphereDir)
        => TryGetLavaLake(config, sphereDir, 0f, out _, out float mask, out _) ? mask : 0f;

    /// <summary>
    /// 0–1 rock mask for volcano cones and calderas (kills grass splat / flora).
    /// Full 1.0 across the entire caldera floor, inner walls, and crater rim.
    /// </summary>
    public static float SampleVolcanoRockMask(PlanetConfig config, SN.Vector3 sphereDir)
    {
        var n = config.GeologyNoise;
        if (n == null || config.Volcanoes == null || config.Volcanoes.Length == 0)
            return 0f;
        if (sphereDir.LengthSquared() < 1e-12f)
            return 0f;
        sphereDir = SN.Vector3.Normalize(sphereDir);

        float best = SampleMagmaBowl(config, sphereDir);
        float land = SampleContinentLand(config, sphereDir, n);
        float columnFade = VolcanoColumnFade(land);
        for (int i = 0; i < config.Volcanoes.Length; i++)
        {
            var v = config.Volcanoes[i];
            if (!TryMatchInlandVolcano(config, n, sphereDir, v, i, out float t, out var hit))
                continue;
            float caldera = VolcanoCalderaFraction(v.CalderaRadius, v.Radius);
            float rock;
            if (t <= caldera)
            {
                rock = hit.Inland;
            }
            else
            {
                float o = (t - caldera) / MathF.Max(1e-4f, 1f - caldera);
                float skirtFade = 1f + (columnFade - 1f) * Smooth01(caldera, 1f, t);
                rock = MathF.Pow(MathF.Max(0f, 1f - o), 1.35f) * hit.Inland * skirtFade;
            }
            if (rock > best)
                best = rock;
        }
        return Math.Clamp(best, 0f, 1f);
    }

    /// <summary>
    /// Lava lake in the caldera hole only. Outer cone walls and rim rock stay dry.
    /// <paramref name="terrainRadius"/> 0 skips the below-lake test (mask-only queries).
    /// </summary>
    public static bool TryGetLavaLake(
        PlanetConfig config,
        SN.Vector3 sphereDir,
        float terrainRadius,
        out float lavaRadius,
        out float mask)
        => TryGetLavaLake(config, sphereDir, terrainRadius, out lavaRadius, out mask, out _);

    public static bool TryGetLavaLake(
        PlanetConfig config,
        SN.Vector3 sphereDir,
        float terrainRadius,
        out float lavaRadius,
        out float mask,
        out string? lavaBiomeName)
    {
        lavaRadius = 0f;
        mask = 0f;
        lavaBiomeName = null;
        var n = config.GeologyNoise;
        if (n == null || sphereDir.LengthSquared() < 1e-12f)
            return false;
        sphereDir = SN.Vector3.Normalize(sphereDir);
        float land = SampleContinentLand(config, sphereDir, n);
        if (land < 0.55f)
            return false;

        var volcanoes = config.Volcanoes;
        if (volcanoes == null || volcanoes.Length == 0)
            return false;

        // Lake surface fraction of volcano height (flat floor is 0.22, crisp rim is 1.0).
        const float lakePeak = 0.56f;

        float best = 0f;
        float bestR = 0f;
        string? bestBiome = null;
        for (int i = 0; i < volcanoes.Length; i++)
        {
            var v = volcanoes[i];
            if (!TryMatchInlandVolcano(config, n, sphereDir, v, i, out float t, out var hit))
                continue;

            float caldera = VolcanoCalderaFraction(v.CalderaRadius, v.Radius);
            if (t >= caldera * 0.92f)
                continue;

            float peak = VolcanoHeightShape(t, v.CalderaRadius, v.Radius, sphereDir, n);
            if (peak >= lakePeak - 0.005f)
                continue;

            // Exact level horizontal lava pool: constant radius from the volcano's
            // leveled pedestal + constant lake offset. Never tilts or pokes out of hills.
            float coneHeight = PlanetConfig.VolcanoHeightMeters(v, config.Radius);
            float lakeAdd = lakePeak * coneHeight * hit.Inland;
            float floorAdd = peak * coneHeight * hit.Inland;
            if (lakeAdd - floorAdd < 0.35f)
                continue;

            float lakeR = config.Radius + hit.CenterBaseHeight + lakeAdd;
            float floorR = config.Radius + hit.CenterBaseHeight + floorAdd;

            if (terrainRadius > 1f && terrainRadius >= lakeR - 0.05f)
                continue;

            // The bowl was leveled away (a building pad, or anything else that
            // removed the cone). Don't leave a lava disk floating in the air.
            if (terrainRadius > 1f && MathF.Abs(terrainRadius - floorR) > MathF.Max(8f, coneHeight * 0.22f))
                continue;

            float inner = 1f - t / MathF.Max(1e-4f, caldera * 0.92f);
            if (inner > best)
            {
                best = inner;
                bestR = lakeR;
                bestBiome = string.IsNullOrWhiteSpace(v.LavaBiomeName) ? "Volcanic" : v.LavaBiomeName;
            }
        }

        if (best < 0.05f)
            return false;
        mask = Math.Clamp(best, 0f, 1f);
        lavaRadius = bestR > 1f ? bestR : config.Radius + 4f;
        lavaBiomeName = bestBiome;
        return true;
    }

    /// <summary>
    /// Meter-scale bumps the height cubemap cannot store. Faded out once the mesh
    /// is coarser than the bumps, so distant chunks stay smooth and skirts hide the join.
    /// Spacing 0 means full detail, which is what walking and digging use.
    /// </summary>
    public static float SampleMicroRelief(PlanetConfig config, SN.Vector3 sphereDir, float spacingMeters, float heightMeters = 0f)
    {
        var n = config.GeologyNoise;
        if (n == null || sphereDir.LengthSquared() < 1e-12f)
            return 0f;

        float fade = 1f;
        if (spacingMeters > 0.01f)
            fade = 1f - Smooth01(2.4f, 6f, spacingMeters);

        sphereDir = SN.Vector3.Normalize(sphereDir);
        float scale = MathF.Max(1f, config.Radius);
        float micro = 0f;
        if (fade > 0.001f)
        {
            float a = n.Noise3D(sphereDir.X * scale * 0.07f, sphereDir.Y * scale * 0.07f, sphereDir.Z * scale * 0.07f);
            float b = n.Noise3D(sphereDir.X * scale * 0.19f + 11.4f, sphereDir.Y * scale * 0.19f, sphereDir.Z * scale * 0.19f - 4.2f);
            float c = n.Noise3D(sphereDir.X * scale * 0.43f - 6.8f, sphereDir.Y * scale * 0.43f + 2.7f, sphereDir.Z * scale * 0.43f);
            micro = (a * 0.62f + b * 0.34f + c * 0.18f) * fade;
        }

        // Mountain faces need meter-scale gullies and ribs. Ridge noise is laid out
        // with the continents, so on a large planet those features are hundreds of
        // meters apart and the near mesh would otherwise stay smooth.
        if (config.MountainRanges is { Length: > 0 } && heightMeters > 6f)
        {
            float relief = MathF.Max(48f, config.MaxSurfaceRelief());
            float alpine = Smooth01(relief * 0.14f, relief * 0.40f, heightMeters);
            if (alpine > 0.02f)
            {
                float gullyFade = spacingMeters <= 0.01f ? 1f : 1f - Smooth01(6.5f, 15f, spacingMeters);
                float ribFade = spacingMeters <= 0.01f ? 1f : 1f - Smooth01(2.0f, 5.2f, spacingMeters);
                if (gullyFade > 0.001f || ribFade > 0.001f)
                {
                    float amp = 4.4f * MathF.Pow(PlanetConfig.ReliefScale(config.Radius), 0.55f);
                    float gully = SoftRidge(n.Noise3D(
                        sphereDir.X * scale * 0.026f + 8.2f,
                        sphereDir.Y * scale * 0.026f - 3.5f,
                        sphereDir.Z * scale * 0.026f + 1.4f), 0.028f);
                    float rib = SoftRidge(n.Noise3D(
                        sphereDir.X * scale * 0.068f - 2.7f,
                        sphereDir.Y * scale * 0.068f + 9.4f,
                        sphereDir.Z * scale * 0.068f - 5.1f), 0.022f);
                    float rock = n.Noise3D(
                        sphereDir.X * scale * 0.19f + 13.6f,
                        sphereDir.Y * scale * 0.19f - 6.2f,
                        sphereDir.Z * scale * 0.19f + 4.8f);
                    float cut = (gully - 0.42f) * 1.15f * gullyFade + (rib - 0.48f) * 0.55f * ribFade;
                    micro += (cut * amp + rock * 0.7f * ribFade) * alpine;
                }
            }
        }

        return micro;
    }

    /// <summary>
    /// Lava rivers sit in carved channels on open ground. Only caldera lakes
    /// need crater walls; testing rivers against a volcano rim deletes the channel
    /// and leaves isolated orange shards.
    /// </summary>
    public static bool LavaRiverSurface(PlanetConfig config, SN.Vector3 sphereDir, BiomeMap? biomeMap)
        => config.LavaRivers is { Length: > 0 }
           && SampleMagmaBowl(config, sphereDir) < 0.08f
           && SampleLavaRiverMask(config, sphereDir, biomeMap) > 0.12f;

    /// <summary>
    /// The lava surface has to sit in a crater. If the cone was leveled away, the
    /// rim is no higher than the disk and the lake would float in the air.
    /// </summary>
    public static bool CraterWallsHoldLava(
        PlanetConfig config,
        SN.Vector3 sphereDir,
        float lavaRadius,
        Func<SN.Vector3, float> surfaceRadius)
    {
        var n = config.GeologyNoise;
        var volcanoes = config.Volcanoes;
        if (n == null || volcanoes == null || volcanoes.Length == 0 || surfaceRadius == null)
            return false;
        if (sphereDir.LengthSquared() < 1e-12f || lavaRadius < 1f)
            return false;
        sphereDir = SN.Vector3.Normalize(sphereDir);

        for (int i = 0; i < volcanoes.Length; i++)
        {
            var v = volcanoes[i];
            float angR = FeatureAngularRadius(v.Radius, config.Radius);
            float featOff = VolcanoFeatureOffset(i, v.Seed);
            if (!TryNearestInlandVolcanoFeature(
                    config, n, sphereDir, angR, v.Density, featOff, v.CalderaRadius, v.Radius,
                    out _, out var center, out _))
                continue;

            float caldera = VolcanoCalderaFraction(v.CalderaRadius, v.Radius);
            float rimAng = angR * Math.Clamp(caldera * 1.08f, 0.2f, 0.92f);
            var seed = MathF.Abs(center.Y) < 0.9f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
            var t0 = SN.Vector3.Cross(seed, center);
            if (t0.LengthSquared() < 1e-10f)
                continue;
            t0 = SN.Vector3.Normalize(t0);
            var t1 = SN.Vector3.Cross(center, t0);
            float cr = MathF.Cos(rimAng);
            float sr = MathF.Sin(rimAng);
            int held = 0;
            for (int k = 0; k < 6; k++)
            {
                float a = k * (MathF.PI / 3f);
                var rim = SN.Vector3.Normalize(center * cr + (t0 * MathF.Cos(a) + t1 * MathF.Sin(a)) * sr);
                if (surfaceRadius(rim) > lavaRadius + 2f)
                    held++;
            }
            return held >= 4;
        }
        return false;
    }

    /// <summary>
    /// Continuous stratovolcano: crisp level rim (height 1.0) at the caldera edge,
    /// wide flat-bottomed caldera bowl (0.22) with steep inner walls inside, and
    /// graceful concave outer flanks with subtle organic radial ridges.
    /// </summary>
    static float VolcanoHeightShape(
        float t,
        float calderaRadius,
        float radius,
        SN.Vector3 sphereDir,
        SimplexNoise n)
    {
        float caldera = VolcanoCalderaFraction(calderaRadius, radius);
        if (t < caldera)
        {
            float u = t / MathF.Max(1e-4f, caldera);
            // Wide flat-ish bowl floor (u <= 0.55) at 0.22, steep smooth inner wall to 1.0 at rim.
            float wall = Smooth01(0.55f, 1f, u);
            return 0.22f + 0.78f * wall;
        }

        float o = (t - caldera) / MathF.Max(1e-4f, 1f - caldera);
        float skirt = MathF.Max(0f, 1f - o);
        float cone = MathF.Pow(skirt, 1.6f);

        // Subtle organic flank ridges on mid-to-lower slopes only (zero at rim & outer edge).
        float ridgeEnv = Smooth01(0.08f, 0.28f, o) * (1f - Smooth01(0.72f, 1f, o));
        if (ridgeEnv > 0.001f)
        {
            float flankN = n.Noise3D(sphereDir.X * 18f, sphereDir.Y * 18f, sphereDir.Z * 18f);
            cone = MathF.Max(0f, cone + flankN * 0.055f * ridgeEnv);
        }
        return cone;
    }

    static float VolcanoCalderaFraction(float calderaRadius, float radius)
        => Math.Clamp(calderaRadius / MathF.Max(0.01f, radius), 0.18f, 0.46f);

    static float VolcanoFeatureOffset(int index, int seed)
        => 41.7f + index * 2.4f + (seed & 1023) * 0.01f;

    /// <summary>
    /// Coastal cliff band is land 0.35–0.78. Centers must sit fully inland of that.
    /// </summary>
    static float VolcanoInlandMask(float land)
        => Smooth01(0.62f, 0.78f, land);

    /// <summary>Fade the cone before it reaches the coastal shelf / cliff face.</summary>
    static float VolcanoColumnFade(float land)
        => Smooth01(0.50f, 0.68f, land);

    readonly struct InlandVolcanoHit
    {
        public InlandVolcanoHit(float inland, float centerLand, float centerBaseHeight)
        {
            Inland = inland;
            CenterLand = centerLand;
            CenterBaseHeight = centerBaseHeight;
        }

        public float Inland { get; }
        public float CenterLand { get; }
        public float CenterBaseHeight { get; }
    }

    static bool TryMatchInlandVolcano(
        PlanetConfig config,
        SimplexNoise n,
        SN.Vector3 sphereDir,
        Game_Engine.Core.Biome.Graph.VolcanoRecipe v,
        int index,
        out float t,
        out InlandVolcanoHit hit)
    {
        t = 1f;
        hit = default;
        float angR = FeatureAngularRadius(v.Radius, config.Radius);
        float featOff = VolcanoFeatureOffset(index, v.Seed);
        if (!TryNearestInlandVolcanoFeature(
                config, n, sphereDir, angR, v.Density, featOff, v.CalderaRadius, v.Radius,
                out t, out var featDir, out float centerBaseHeight))
            return false;

        float centerLand = SampleContinentLand(config, featDir, n);
        float inland = VolcanoInlandMask(centerLand);
        if (centerLand < 0.72f || inland < 0.2f)
            return false;
        hit = new InlandVolcanoHit(inland, centerLand, centerBaseHeight);
        return true;
    }

    static bool TryNearestInlandVolcanoFeature(
        PlanetConfig config,
        SimplexNoise n,
        SN.Vector3 dir,
        float angRadius,
        float density,
        float offset,
        float calderaRadius,
        float volcanoRadius,
        out float t,
        out SN.Vector3 featDir,
        out float centerBaseHeight)
    {
        t = 1f;
        featDir = dir;
        centerBaseHeight = 12f;
        int count = Math.Clamp((int)(12f + Math.Clamp(density, 0.05f, 1f) * 48f), 12, 36);
        var scatter = InlandVolcanoScatter(config, n, count, offset, angRadius, calderaRadius, volcanoRadius);
        var feats = scatter.Dirs;
        var baseHeights = scatter.CenterBaseHeights;
        float best = 4f;
        int bestIdx = -1;
        for (int i = 0; i < feats.Length; i++)
        {
            var feat = feats[i];
            float d = MathF.Acos(Math.Clamp(SN.Vector3.Dot(dir, feat), -1f, 1f));
            if (d < best)
            {
                best = d;
                bestIdx = i;
            }
        }

        if (bestIdx < 0 || best > angRadius)
            return false;
        featDir = feats[bestIdx];
        centerBaseHeight = bestIdx < baseHeights.Length ? baseHeights[bestIdx] : 12f;
        t = best / MathF.Max(1e-4f, angRadius);
        return true;
    }

    /// <summary>
    /// Feature centres for one recipe. The scatter depends on the noise and the recipe,
    /// never on the point being sampled, so it is built once and reused. Rebuilding it
    /// was three noise calls per centre, plus seven continent samples per volcano
    /// centre, on every height, lava and water sample.
    /// </summary>
    sealed class FeatureScatter
    {
        public SimplexNoise Noise = null!;
        public int Count;
        public float Offset;
        /// <summary>Volcano centres only: the entries below are part of the key.</summary>
        public bool InlandOnly;
        /// <summary>Inland landmark POI anchors (preserves original land anchors, fills ocean slots with extra land anchors).</summary>
        public bool LandmarkInland;
        public float MinSpacingAng;
        public float AngRadius;
        public float CalderaRadius;
        public float VolcanoRadius;
        public float PlanetRadius;
        public bool HasAuthoredRanges;
        public float[] Continents = Array.Empty<float>();
        public SN.Vector3[] Dirs = Array.Empty<SN.Vector3>();
        public float[] CenterBaseHeights = Array.Empty<float>();
    }

    static FeatureScatter[] s_scatters = Array.Empty<FeatureScatter>();
    static readonly object s_scatterLock = new();
    const int MaxFeatureScatters = 256;

    /// <summary>Jittered centres in generation order, same values the per-sample loop produced.</summary>
    static SN.Vector3[] FeatureDirs(SimplexNoise n, int count, float offset)
    {
        var sets = System.Threading.Volatile.Read(ref s_scatters);
        for (int i = 0; i < sets.Length; i++)
        {
            var s = sets[i];
            if (!s.InlandOnly && !s.LandmarkInland && ReferenceEquals(s.Noise, n) && s.Count == count && s.Offset == offset)
                return s.Dirs;
        }

        var dirs = new SN.Vector3[count];
        for (int i = 0; i < count; i++)
        {
            float z = 1f - 2f * (i + 0.5f) / count;
            float rr = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
            float theta = i * 2.3999632f + offset;
            var feat = new SN.Vector3(MathF.Cos(theta) * rr, z, MathF.Sin(theta) * rr);
            float jx = n.Noise3D(feat.X * 3.1f + offset, feat.Y * 3.1f, feat.Z * 3.1f);
            float jy = n.Noise3D(feat.Y * 3.1f, feat.Z * 3.1f + offset, feat.X * 3.1f);
            float jz = n.Noise3D(feat.Z * 3.1f + offset, feat.X * 3.1f, feat.Y * 3.1f);
            dirs[i] = SN.Vector3.Normalize(feat + new SN.Vector3(jx, jy, jz) * 0.18f);
        }
        PublishScatter(new FeatureScatter { Noise = n, Count = count, Offset = offset, Dirs = dirs });
        return dirs;
    }

    /// <summary>
    /// Deterministic level pedestal base elevation at a volcano center.
    /// Computed once per volcano center in <see cref="InlandVolcanoScatter"/> so
    /// both terrain generation and <see cref="TryGetLavaLake"/> share the exact height.
    /// </summary>
    static float ComputeVolcanoCenterBaseHeight(PlanetConfig config, SimplexNoise n, SN.Vector3 featDir)
    {
        float land = SampleContinentLand(config, featDir, n);
        float baseH = 12f;
        if (land > 0.42f)
        {
            bool hasAuthoredRanges = config.MountainRanges is { Length: > 0 };
            float legacyScale = hasAuthoredRanges ? 0.26f : 0.72f;
            float inland = Smooth01(0.48f, 0.78f, land);
            float r1 = SoftRidge(n.Noise3D(
                featDir.X * 2.1f + 1.4f, featDir.Y * 2.1f, featDir.Z * 2.1f - 0.7f), 0.045f);
            float r2 = SoftRidge(n.Noise3D(
                featDir.X * 4.8f - 4.2f, featDir.Y * 4.8f + 2.1f, featDir.Z * 4.8f), 0.055f);
            float ranges = r1 * (0.62f + 0.38f * r2);
            // Same planet scale as the land in ApplyGraphGeology, or the cone sinks into a flattened dip.
            baseH += ranges * inland * 34f * legacyScale * PlanetConfig.ReliefScale(config.Radius);
        }
        return baseH;
    }

    /// <summary>The centres from <see cref="FeatureDirs"/> whose caldera sits on the continent, in the same order.</summary>
    static FeatureScatter InlandVolcanoScatter(
        PlanetConfig config,
        SimplexNoise n,
        int count,
        float offset,
        float angRadius,
        float calderaRadius,
        float volcanoRadius)
    {
        var continents = config.Continents;
        bool hasAuthoredRanges = config.MountainRanges is { Length: > 0 };
        var sets = System.Threading.Volatile.Read(ref s_scatters);
        for (int i = 0; i < sets.Length; i++)
        {
            var s = sets[i];
            if (s.InlandOnly
                && ReferenceEquals(s.Noise, n)
                && s.Count == count
                && s.Offset == offset
                && s.AngRadius == angRadius
                && s.CalderaRadius == calderaRadius
                && s.VolcanoRadius == volcanoRadius
                && s.PlanetRadius == config.Radius
                && s.HasAuthoredRanges == hasAuthoredRanges
                && SameContinents(s.Continents, continents))
                return s;
        }

        var all = FeatureDirs(n, count, offset);
        var fit = new System.Collections.Generic.List<SN.Vector3>(all.Length);
        var baseHeights = new System.Collections.Generic.List<float>(all.Length);
        for (int i = 0; i < all.Length; i++)
        {
            if (VolcanoCenterFitsInland(config, n, all[i], angRadius, calderaRadius, volcanoRadius))
            {
                fit.Add(all[i]);
                baseHeights.Add(ComputeVolcanoCenterBaseHeight(config, n, all[i]));
            }
        }
        var scatter = new FeatureScatter
        {
            Noise = n,
            Count = count,
            Offset = offset,
            InlandOnly = true,
            AngRadius = angRadius,
            CalderaRadius = calderaRadius,
            VolcanoRadius = volcanoRadius,
            PlanetRadius = config.Radius,
            HasAuthoredRanges = hasAuthoredRanges,
            Continents = SnapshotContinents(continents),
            Dirs = fit.ToArray(),
            CenterBaseHeights = baseHeights.ToArray()
        };
        PublishScatter(scatter);
        return scatter;
    }

    /// <summary>
    /// Deterministic inland anchors for a <see cref="LandmarkPoiRecipe"/>.
    /// Keeps every inland anchor from the primary <see cref="FeatureDirs"/> pass (preserving
    /// any previously baked terrain pads) and refills slots lost to ocean basins from an
    /// oversampled candidate ring so authored <c>MaxCount</c> actually lands on continents.
    /// </summary>
    static SN.Vector3[] InlandLandmarkScatter(
        PlanetConfig config,
        SimplexNoise n,
        int count,
        float offset,
        float minSpacingAng)
    {
        var continents = config.Continents;
        var sets = System.Threading.Volatile.Read(ref s_scatters);
        for (int i = 0; i < sets.Length; i++)
        {
            var s = sets[i];
            if (s.LandmarkInland
                && ReferenceEquals(s.Noise, n)
                && s.Count == count
                && s.Offset == offset
                && s.MinSpacingAng == minSpacingAng
                && SameContinents(s.Continents, continents))
                return s.Dirs;
        }

        var fit = new System.Collections.Generic.List<SN.Vector3>(count);
        var primary = FeatureDirs(n, count, offset);
        for (int i = 0; i < primary.Length && fit.Count < count; i++)
        {
            if (!IsOceanBasinColumn(config, primary[i]))
                fit.Add(primary[i]);
        }

        if (fit.Count < count)
        {
            int poolCount = Math.Clamp(count * 5, 64, 256);
            var pool = FeatureDirs(n, poolCount, offset + 73.7f);
            float cosStrict = MathF.Cos(MathF.Max(0.002f, minSpacingAng));
            for (int pass = 0; pass < 2 && fit.Count < count; pass++)
            {
                float cosLimit = pass == 0 ? cosStrict : MathF.Cos(MathF.Max(0.001f, minSpacingAng * 0.5f));
                for (int i = 0; i < pool.Length && fit.Count < count; i++)
                {
                    var cand = pool[i];
                    if (IsOceanBasinColumn(config, cand))
                        continue;
                    bool tooClose = false;
                    for (int j = 0; j < fit.Count; j++)
                    {
                        if (SN.Vector3.Dot(cand, fit[j]) > cosLimit)
                        {
                            tooClose = true;
                            break;
                        }
                    }
                    if (!tooClose)
                        fit.Add(cand);
                }
            }
        }

        var dirs = fit.Count > 0 ? fit.ToArray() : primary;
        PublishScatter(new FeatureScatter
        {
            Noise = n,
            Count = count,
            Offset = offset,
            LandmarkInland = true,
            MinSpacingAng = minSpacingAng,
            Continents = SnapshotContinents(continents),
            Dirs = dirs
        });
        return dirs;
    }

    /// <summary>Everything <see cref="SampleContinentLand"/> reads from the continent list.</summary>
    static float[] SnapshotContinents(Game_Engine.Core.Biome.Graph.ContinentRecipe[]? continents)
    {
        if (continents == null || continents.Length == 0)
            return Array.Empty<float>();
        var snap = new float[continents.Length * 3];
        for (int i = 0; i < continents.Length; i++)
        {
            snap[i * 3] = continents[i].Frequency;
            snap[i * 3 + 1] = continents[i].Threshold;
            snap[i * 3 + 2] = continents[i].Strength;
        }
        return snap;
    }

    static bool SameContinents(float[] snap, Game_Engine.Core.Biome.Graph.ContinentRecipe[]? continents)
    {
        int len = continents?.Length ?? 0;
        if (snap.Length != len * 3)
            return false;
        for (int i = 0; i < len; i++)
        {
            var c = continents![i];
            if (snap[i * 3] != c.Frequency || snap[i * 3 + 1] != c.Threshold || snap[i * 3 + 2] != c.Strength)
                return false;
        }
        return true;
    }

    /// <summary>Mesh jobs and the game thread sample at once: readers take a snapshot, writers swap in a new array.</summary>
    static void PublishScatter(FeatureScatter scatter)
    {
        lock (s_scatterLock)
        {
            var old = s_scatters;
            // Oldest first, so a planet rebuilt with a new seed ages its old scatters out.
            int keep = Math.Min(old.Length, MaxFeatureScatters - 1);
            var next = new FeatureScatter[keep + 1];
            Array.Copy(old, old.Length - keep, next, 0, keep);
            next[keep] = scatter;
            System.Threading.Volatile.Write(ref s_scatters, next);
        }
    }

    static bool VolcanoCenterFitsInland(
        PlanetConfig config,
        SimplexNoise n,
        SN.Vector3 featDir,
        float angRadius,
        float calderaRadius,
        float volcanoRadius)
    {
        if (SampleContinentLand(config, featDir, n) < 0.72f)
            return false;

        var seed = MathF.Abs(featDir.Y) < 0.9f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
        var t0 = SN.Vector3.Cross(seed, featDir);
        if (t0.LengthSquared() < 1e-10f)
            return true;
        t0 = SN.Vector3.Normalize(t0);
        var t1 = SN.Vector3.Cross(featDir, t0);

        // Only the caldera must stay off the cliff/ocean. Requiring the full
        // cone plus a wide margin rejected every candidate on this planet.
        float caldera = VolcanoCalderaFraction(calderaRadius, volcanoRadius);
        float ring = MathF.Max(0.016f, angRadius * caldera * 1.2f);
        float cr = MathF.Cos(ring);
        float sr = MathF.Sin(ring);
        for (int k = 0; k < 6; k++)
        {
            float a = k * (MathF.PI / 3f);
            var p = SN.Vector3.Normalize(featDir * cr + (t0 * MathF.Cos(a) + t1 * MathF.Sin(a)) * sr);
            if (SampleContinentLand(config, p, n) < 0.58f)
                return false;
        }
        return true;
    }

    static float FeatureAngularRadius(float radius, float planetRadius)
        => radius > 1.5f
            ? radius / MathF.Max(1f, planetRadius)
            : MathF.Max(0.02f, radius);

    static bool TryNearestFeature(
        SimplexNoise n, SN.Vector3 dir, float angRadius, float density, float offset,
        out float t, out float ang)
        => TryNearestFeature(n, dir, angRadius, density, offset, out t, out ang, out _);

    static bool TryNearestFeature(
        SimplexNoise n, SN.Vector3 dir, float angRadius, float density, float offset,
        out float t, out float ang, out SN.Vector3 featDir)
    {
        t = 1f;
        ang = 99f;
        featDir = dir;
        int count = Math.Clamp((int)(6f + Math.Clamp(density, 0.05f, 1f) * 36f), 5, 24);
        var feats = FeatureDirs(n, count, offset);
        float best = 4f;
        var bestFeat = dir;
        for (int i = 0; i < feats.Length; i++)
        {
            var feat = feats[i];
            float d = MathF.Acos(Math.Clamp(SN.Vector3.Dot(dir, feat), -1f, 1f));
            if (d < best)
            {
                best = d;
                bestFeat = feat;
            }
        }

        if (best > angRadius)
            return false;
        featDir = bestFeat;
        ang = best;
        t = best / MathF.Max(1e-4f, angRadius);
        return true;
    }

    static float Smooth01(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / MathF.Max(1e-5f, edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    public static float SampleHeight(
        PlanetConfig config,
        BiomeMap biomeMap,
        FractalNoise[] biomeNoises,
        FractalNoise? erosionNoise,
        FractalNoise? ridgeNoise,
        FractalNoise? basinNoise,
        SN.Vector3 sphereDir,
        PlanetWaterCarveContext? waterCarve)
    {
        float height = SampleHeight(
            config, biomeMap, biomeNoises, erosionNoise, ridgeNoise, basinNoise, sphereDir);
        if (waterCarve == null)
            return height;

        return PlanetWaterSampler.ApplyWaterCarving(
            height,
            sphereDir,
            waterCarve.Config,
            biomeMap,
            waterCarve.RiverPrimary,
            waterCarve.RiverMeander,
            waterCarve.ClimateAtlas);
    }
}
