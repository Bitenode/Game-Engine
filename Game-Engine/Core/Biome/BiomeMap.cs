using System;
using System.Collections.Generic;
using Game_Engine.Core.Noise;
using Game_Engine.Core.Planet;
using SN = System.Numerics;

namespace Game_Engine.Core.Biome;

/// <summary>Biome + blend weight pair.</summary>
public struct BiomeBlend
{
    public BiomeDefinition Biome;
    public float Weight;
}

/// <summary>
/// Maps any point on the planet surface to a weighted blend of biomes using
/// a Whittaker-style diagram (temperature vs. moisture) with optional altitude
/// dependence, noise-distorted edges, and graph-driven parameters.
/// Includes altitude lapse, water moisture, and rain-shadow coupling.
/// </summary>
public sealed class BiomeMap
{
    readonly SimplexNoise _tempNoise;
    readonly SimplexNoise _moistNoise;
    readonly SimplexNoise _edgeNoise;
    readonly BiomeDefinition[] _biomes;
    readonly float _noiseScale;

    readonly float _tempLatWeight;
    readonly float _tempNoiseWeight;
    readonly float _moistureNoiseScale;
    readonly float _altitudeWeight;
    readonly float _edgeDistortionFreq;
    readonly float _edgeDistortionAmp;
    readonly float _altitudeSeaLevel;
    readonly float _altitudeMaxHeight;
    readonly float _heightAmplitudeRef;

    PlanetConfig? _config;
    SimplexNoise? _riverPrimary;
    SimplexNoise? _riverMeander;
    FractalNoise? _ridgeNoise;

    // The last answer, per thread, reused only for the very same question. It used to be
    // one slot shared by every thread and reused for any point within about 24 m in the
    // same frame. That made the answer depend on what was asked before it: the height
    // bake walks neighbouring texels, so it smeared biome borders into steps, while a
    // coarse chunk asking far-apart points got the true answer. The same ground then
    // changed shape when it refined. Mesh jobs and the bake also raced on the one slot.
    // Now a small exact-key memo per thread: a mesh job asks for one vertex's biomes
    // from the shell, the shore sand, the water sheet and the river carve, and then
    // again for the water patch on the same grid. Keyed on this map, its settings
    // version and the recipe, so a bake or graph apply never reads stale blends.
    [ThreadStatic] static ColumnSampleMemo<BiomeBlend[]>? t_memo;
    int _version;

    [ThreadStatic] static (BiomeDefinition biome, float dist)[]? t_candidates;
    static readonly Comparison<(BiomeDefinition biome, float dist)> s_byDistance =
        static (a, b) => a.dist.CompareTo(b.dist);

    bool _useSelectClassifier;

    /// <summary>When true (BiomeSelect wired), altitude weighs more in classification.</summary>
    public bool UseSelectClassifier
    {
        get => _useSelectClassifier;
        set
        {
            if (_useSelectClassifier == value) return;
            _useSelectClassifier = value;
            _version++;
        }
    }

    /// <summary>
    /// Baked climate for the current recipe. When set, <see cref="GetBiomes(SN.Vector3, float)"/>
    /// reads temperature/moisture from the atlas (bilinear, 256² per face) instead of
    /// re-running the river/rain-shadow/wetland noise stack on every call — that stack
    /// made each biome lookup ~0.3 ms, which was most of the cost of building a chunk.
    /// Ignored when its recipe hash no longer matches the config. Clear before a bake.
    /// </summary>
    public PlanetClimateAtlas? ClimateAtlas
    {
        get => _climateAtlas;
        set
        {
            if (ReferenceEquals(_climateAtlas, value)) return;
            _climateAtlas = value;
            _version++;
        }
    }
    PlanetClimateAtlas? _climateAtlas;

    bool TrySampleAtlasClimate(SN.Vector3 dir, float altitude, out float temperature, out float moisture)
    {
        var atlas = ClimateAtlas;
        if (atlas == null || (_config != null && atlas.RecipeHash != _config.RecipeHash))
        {
            temperature = 0f;
            moisture = 0f;
            return false;
        }

        atlas.Sample(dir, out temperature, out moisture, out float height, out _, out _, out _, out _);
        // The atlas texel was cooled by the lapse rate at its own surface altitude.
        // Re-apply the lapse for the altitude actually asked for (none when altitude < 0,
        // matching GetTemperature).
        float lapse = Math.Clamp(_config?.AltitudeLapseRate ?? 0.35f, 0f, 1.5f);
        float altAtlas = NormalizeAltitude(height);
        float altHere = altitude >= 0f ? altitude : 0f;
        temperature = Math.Clamp(temperature + (altAtlas - altHere) * lapse, 0f, 1f);
        return true;
    }

    public BiomeMap(int seed, BiomeDefinition[]? biomes = null, float noiseScale = 2f,
        float tempLatWeight = 1f, float tempNoiseWeight = 0.15f,
        float moistureNoiseScale = 3f, float altitudeWeight = 0.3f,
        float edgeDistortionFreq = 0.01f, float edgeDistortionAmp = 0.1f,
        float altitudeSeaLevel = 0f, float altitudeMaxHeight = 1f, float heightAmplitudeRef = 50f)
    {
        _tempNoise = new SimplexNoise(seed + 5000);
        _moistNoise = new SimplexNoise(seed + 6000);
        _edgeNoise = new SimplexNoise(seed + 7000);
        _biomes = biomes ?? BiomeDefinition.AllPresets;
        _noiseScale = noiseScale;
        _tempLatWeight = tempLatWeight;
        _tempNoiseWeight = tempNoiseWeight;
        _moistureNoiseScale = moistureNoiseScale;
        _altitudeWeight = altitudeWeight;
        _edgeDistortionFreq = edgeDistortionFreq;
        _edgeDistortionAmp = edgeDistortionAmp;
        _altitudeSeaLevel = altitudeSeaLevel;
        _altitudeMaxHeight = altitudeMaxHeight;
        _heightAmplitudeRef = heightAmplitudeRef > 1f ? heightAmplitudeRef : 50f;
    }

    /// <summary>Normalize terrain height (offset from planet radius, meters) to [0,1].</summary>
    public float NormalizeAltitude(float heightFromRadius)
    {
        float maxH = _altitudeMaxHeight;
        if (maxH <= 1.001f)
            maxH = _heightAmplitudeRef * MathF.Max(maxH, 0.01f);
        float span = MathF.Max(maxH - _altitudeSeaLevel, 1e-4f);
        return Math.Clamp((heightFromRadius - _altitudeSeaLevel) / span, 0f, 1f);
    }

    /// <summary>
    /// Bind water / ridge samples used by moisture coupling. Safe to call before climate atlas bake.
    /// Does not sample full terrain height (avoids recursion through <see cref="PlanetSurfaceUtility.SampleHeight"/>).
    /// </summary>
    public void BindClimateCoupling(
        PlanetConfig? config,
        SimplexNoise? riverPrimary = null,
        SimplexNoise? riverMeander = null,
        FractalNoise? ridgeNoise = null)
    {
        _config = config;
        _riverPrimary = riverPrimary;
        _riverMeander = riverMeander;
        _ridgeNoise = ridgeNoise;
        _version++;
    }

    /// <summary>
    /// Call after mutating settings this map reads from its bound <see cref="PlanetConfig"/>
    /// (ecotones, lapse rate, latitude bands…) so memoised blends are dropped.
    /// </summary>
    public void InvalidateBiomeCache() => _version++;

    /// <summary>Changes whenever a setting that alters <see cref="GetBiomes(SN.Vector3, float)"/> changes.</summary>
    public int CacheVersion => _version;

    long MemoTag => unchecked(((long)_version << 32) ^ (long)(_config?.RecipeHash ?? 0UL));

    /// <summary>
    /// Get blended biomes at a point on the unit sphere (no altitude).
    /// Returns up to 4 biomes sorted by weight descending.
    /// </summary>
    public BiomeBlend[] GetBiomes(SN.Vector3 sphereDir) => GetBiomes(sphereDir, -1f);

    /// <summary>
    /// Get blended biomes at a point on the unit sphere with normalized altitude.
    /// Altitude in [0,1] where 0=lowest terrain, 1=highest. Pass -1 to ignore altitude.
    /// </summary>
    public BiomeBlend[] GetBiomes(SN.Vector3 sphereDir, float altitude)
    {
        var memo = t_memo ??= new ColumnSampleMemo<BiomeBlend[]>(2048);
        long tag = MemoTag;
        Planet.ColumnSampleStats.Mine.BiomeCalls++;
        if (memo.TryGet(this, tag, sphereDir, altitude, out var cached))
            return cached;
        Planet.ColumnSampleStats.Mine.BiomeEvals++;

        if (!TrySampleAtlasClimate(sphereDir, altitude, out float temperature, out float moisture))
        {
            temperature = GetTemperature(sphereDir, altitude);
            moisture = GetMoisture(sphereDir, altitude);
        }

        // Ecotone edge noise override
        float edgeAmp = _edgeDistortionAmp;
        var ecotones = _config?.Ecotones;
        if (ecotones is { Length: > 0 })
        {
            for (int e = 0; e < ecotones.Length; e++)
            {
                if (ecotones[e].EdgeNoiseAmp > edgeAmp)
                    edgeAmp = ecotones[e].EdgeNoiseAmp;
            }
        }

        // Noise-distorted edges
        if (edgeAmp > 0f)
        {
            float edgeScale = _edgeDistortionFreq * _noiseScale * 10f;
            float tOff = _edgeNoise.Noise3D(sphereDir.X * edgeScale,
                                              sphereDir.Y * edgeScale,
                                              sphereDir.Z * edgeScale) * edgeAmp;
            float mOff = _edgeNoise.Noise3D(sphereDir.X * edgeScale + 100f,
                                              sphereDir.Y * edgeScale + 100f,
                                              sphereDir.Z * edgeScale + 100f) * edgeAmp;
            temperature = Math.Clamp(temperature + tOff, 0f, 1f);
            moisture = Math.Clamp(moisture + mOff, 0f, 1f);
        }

        // Mesh jobs call this from several threads, so the scratch is per thread.
        // A new list per call was five allocations for every terrain sample.
        var candidates = t_candidates;
        if (candidates == null || candidates.Length < _biomes.Length)
            t_candidates = candidates = new (BiomeDefinition biome, float dist)[Math.Max(16, _biomes.Length)];
        int candidateCount = 0;

        foreach (var b in _biomes)
        {
            float tempCenter = (b.MinTemperature + b.MaxTemperature) * 0.5f;
            float moistCenter = (b.MinMoisture + b.MaxMoisture) * 0.5f;

            bool inRange = temperature >= b.MinTemperature && temperature <= b.MaxTemperature
                        && moisture >= b.MinMoisture && moisture <= b.MaxMoisture;

            float dt = temperature - tempCenter;
            float dm = moisture - moistCenter;
            float dist = MathF.Sqrt(dt * dt + dm * dm);

            // Altitude-based biome preference
            float altW = _altitudeWeight;
            if (UseSelectClassifier)
                altW = MathF.Max(altW, 0.45f);

            if (altitude >= 0f && altW > 0f)
            {
                float altCenter = (b.MinAltitude + b.MaxAltitude) * 0.5f;
                float altRange = (b.MaxAltitude - b.MinAltitude) * 0.5f + 0.01f;
                float altDist = MathF.Abs(altitude - altCenter) / altRange;
                dist += altDist * altW;

                bool altInRange = altitude >= b.MinAltitude && altitude <= b.MaxAltitude;
                if (altInRange) dist *= 0.7f;
                else if (UseSelectClassifier) dist *= 1.35f;
            }

            if (inRange)
                dist *= 0.25f;

            dist += SnowBiomeLatitudePenalty(b, sphereDir, altitude);
            dist *= IceSheetDistanceScale(b, temperature, altitude, sphereDir);
            dist *= WetlandDistanceScale(b, moisture, altitude);

            candidates[candidateCount++] = (b, dist);
        }

        // Same sort List.Sort ran, so equal distances keep the order they had.
        candidates.AsSpan(0, candidateCount).Sort(s_byDistance);

        int count = Math.Min(4, candidateCount);
        var results = new BiomeBlend[count];

        if (count == 0)
            return CacheBiomes(sphereDir, altitude, results);
        if (count == 1)
        {
            results[0] = new BiomeBlend { Biome = candidates[0].biome, Weight = 1f };
            return CacheBiomes(sphereDir, altitude, results);
        }

        // Sharper weighting: use squared inverse distance so the closest biome
        // dominates strongly, preventing all biomes from blending into mud.
        // Ecotone overrides can adjust BlendSharpness between matching biome pairs.
        float sharpnessExp = 2f;
        if (ecotones is { Length: > 0 } && count >= 2)
        {
            string n0 = candidates[0].biome.Name;
            string n1 = candidates[1].biome.Name;
            for (int e = 0; e < ecotones.Length; e++)
            {
                var ec = ecotones[e];
                bool matchAB =
                    (string.IsNullOrWhiteSpace(ec.BiomeA) || string.Equals(ec.BiomeA, n0, StringComparison.OrdinalIgnoreCase))
                    && (string.IsNullOrWhiteSpace(ec.BiomeB) || string.Equals(ec.BiomeB, n1, StringComparison.OrdinalIgnoreCase));
                bool matchBA =
                    (string.IsNullOrWhiteSpace(ec.BiomeA) || string.Equals(ec.BiomeA, n1, StringComparison.OrdinalIgnoreCase))
                    && (string.IsNullOrWhiteSpace(ec.BiomeB) || string.Equals(ec.BiomeB, n0, StringComparison.OrdinalIgnoreCase));
                if (matchAB || matchBA)
                {
                    float mask = _config != null
                        ? PlanetSurfaceUtility.SampleNodeMask(_config, ec.NodeId, sphereDir, altitude >= 0f ? altitude : 0.5f)
                        : 1f;
                    float targetExp = Math.Clamp(ec.BlendSharpness, 0.25f, 6f) * (2f / 1.5f);
                    sharpnessExp = 2f + (targetExp - 2f) * mask;
                    break;
                }
            }
        }

        float totalInvDist = 0f;
        for (int i = 0; i < count; i++)
        {
            float invDist = 1f / (candidates[i].dist + 0.01f);
            invDist = MathF.Abs(sharpnessExp - 2f) < 1e-3f ? invDist * invDist : MathF.Pow(invDist, sharpnessExp);
            results[i] = new BiomeBlend { Biome = candidates[i].biome, Weight = invDist };
            totalInvDist += invDist;
        }

        for (int i = 0; i < count; i++)
            results[i].Weight /= totalInvDist;

        return CacheBiomes(sphereDir, altitude, results);
    }

    BiomeBlend[] CacheBiomes(SN.Vector3 sphereDir, float altitude, BiomeBlend[] results)
    {
        t_memo?.Set(this, MemoTag, sphereDir, altitude, results);
        return results;
    }

    /// <summary>Splat slot for a named biome, or -1 if the graph did not include it.</summary>
    public int FindBiomeSlot(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || _biomes == null)
            return -1;
        for (int i = 0; i < _biomes.Length; i++)
        {
            if (string.Equals(_biomes[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return Math.Clamp((int)_biomes[i].BiomeIndex, 0, 7);
        }
        return -1;
    }

    /// <summary>Get the dominant (highest-weight) biome at a sphere direction.</summary>
    public BiomeDefinition GetDominantBiome(SN.Vector3 sphereDir) => GetDominantBiome(sphereDir, -1f);

    public BiomeDefinition GetDominantBiome(SN.Vector3 sphereDir, float altitude)
    {
        var blends = GetBiomes(sphereDir, altitude);
        return blends.Length > 0 ? blends[0].Biome : BiomeDefinition.Grassland;
    }

    public float GetTemperature(SN.Vector3 dir) => GetTemperature(dir, -1f);

    /// <summary>
    /// Latitude + noise temperature, plus altitude lapse when <paramref name="altitude"/> is in [0,1].
    /// </summary>
    public float GetTemperature(SN.Vector3 dir, float altitude)
    {
        float latitude = MathF.Abs(dir.Y);
        float baseTemp = 1f - latitude * _tempLatWeight;
        float noise = _tempNoise.Noise3D(dir.X * _noiseScale, dir.Y * _noiseScale, dir.Z * _noiseScale);
        float temp = baseTemp + noise * _tempNoiseWeight;

        if (_config != null)
            temp += _config.TemperatureBias + SampleLatitudeBandBias(dir, wantTemp: true);

        if (altitude >= 0f)
        {
            float lapse = _config?.AltitudeLapseRate ?? 0.35f;
            temp -= altitude * Math.Clamp(lapse, 0f, 1.5f);
        }

        return Math.Clamp(temp, 0f, 1f);
    }

    public float GetMoisture(SN.Vector3 dir) => GetMoisture(dir, -1f);

    /// <summary>
    /// The part of the moisture that depends on the direction alone. One terrain height asks for the
    /// climate at four or five altitudes, and rivers, ridges and mountain ranges were worked out again
    /// for each of them. That was most of the time a surface bake took.
    /// </summary>
    struct MoistureColumn
    {
        public float Base;
        public bool HasShadow;
        public OrographicColumn Here, Up, Down;
    }

    struct OrographicColumn
    {
        public float Field;
        public float Mountain;
    }

    [ThreadStatic] static ColumnSampleMemo<MoistureColumn>? t_moistureMemo;

    MoistureColumn GetMoistureColumn(SN.Vector3 dir)
    {
        var memo = t_moistureMemo ??= new ColumnSampleMemo<MoistureColumn>(2048);
        long tag = MemoTag;
        if (memo.TryGet(this, tag, dir, 0f, out var column))
            return column;

        float mScale = _noiseScale * _moistureNoiseScale;
        float noise = _moistNoise.Noise3D(dir.X * mScale, dir.Y * mScale, dir.Z * mScale);
        float moist = (noise + 1f) * 0.5f;

        if (_config != null)
            moist += _config.MoistureBias + SampleLatitudeBandBias(dir, wantTemp: false);

        moist += SampleWaterMoistureBoost(dir);

        column = default;
        column.Base = moist;
        SampleRainShadowColumn(dir, ref column);
        memo.Set(this, tag, dir, 0f, column);
        return column;
    }

    /// <summary>
    /// Base moisture noise + water proximity boost − rain-shadow on ridge lee sides.
    /// </summary>
    public float GetMoisture(SN.Vector3 dir, float altitude)
    {
        var column = GetMoistureColumn(dir);
        float moist = column.Base;
        moist -= RainShadow(column, altitude);
        moist += SampleWetlandMoistureBoost(dir, altitude);

        return Math.Clamp(moist, 0f, 1f);
    }
    /// <summary>0–1 climate moisture used to bias shore sand (no biome recursion).</summary>
    public float SampleShoreClimateWeight(SN.Vector3 dir, float altitude = -1f)
    {
        // Baked moisture when there is one: this runs for every shell vertex and
        // the live stack (river proximity, rain shadow, wetlands) is the slow part.
        if (!TrySampleAtlasClimate(dir, altitude, out _, out float moist))
            moist = GetMoisture(dir, altitude);
        float bias = _config?.ShoreClimateBias ?? 0.35f;
        // Wet climates thicken the sand band; arid climates thin it.
        return Math.Clamp(0.55f + (moist - 0.5f) * 2f * bias, 0.25f, 1.35f);
    }

    float SampleWaterMoistureBoost(SN.Vector3 dir)
    {
        if (_config == null)
            return 0f;

        float boost = Math.Clamp(_config.WaterMoistureBoost, 0f, 1f);
        if (boost <= 1e-4f)
            return 0f;

        float prox = 0f;
        var paths = _config.WaterPaths;
        if (paths is { Length: > 0 } && _riverPrimary != null)
        {
            for (int i = 0; i < paths.Length && i < PlanetWaterSampler.MaxWaterPaths; i++)
            {
                // Skip biome filter to avoid GetBiomes → GetMoisture recursion.
                float mask = PlanetWaterSampler.SampleRiverMask(
                    dir, paths[i], _riverPrimary, _riverMeander, biomeMap: null,
                    coordinateRadius: _config.Radius);
                prox = MathF.Max(prox, mask);
            }
        }
        else if (_config.HasRiver && _riverPrimary != null)
        {
            float mask = PlanetWaterSampler.SampleRiverMask(
                dir,
                new PlanetWaterPath
                {
                    Width = MathF.Max(_config.RiverWidth * 2.5f, 0.04f),
                    Depth = _config.RiverDepth,
                    Frequency = _config.RiverFrequency,
                    Meander = _config.RiverMeander,
                    AllowedBiomes = Array.Empty<string>()
                },
                _riverPrimary,
                _riverMeander,
                biomeMap: null,
                coordinateRadius: _config.Radius);
            prox = MathF.Max(prox, mask);
        }

        var bodies = _config.WaterBodies;
        if (bodies is { Length: > 0 })
        {
            for (int i = 0; i < bodies.Length && i < PlanetWaterSampler.MaxWaterBodies; i++)
            {
                var body = bodies[i];
                // Cheap coastal / lake moisture: ocean and lakes always contribute a soft halo.
                float kindBoost = body.Kind switch
                {
                    PlanetWaterBodyKind.Ocean => 0.55f,
                    PlanetWaterBodyKind.Lake => 0.75f,
                    PlanetWaterBodyKind.Pond => 0.45f,
                    _ => 0.4f
                };
                // Soft angular noise halo around water-friendly latitudes / basins.
                float halo = 0.5f + 0.5f * _moistNoise.Noise3D(
                    dir.X * 4.2f + i * 17.1f,
                    dir.Y * 4.2f,
                    dir.Z * 4.2f + body.FillFraction * 9f);
                float fillBias = 1f - MathF.Abs(body.FillFraction - 0.5f) * 0.4f;
                prox = MathF.Max(prox, kindBoost * halo * fillBias * MathF.Max(0.35f, body.ShoreWidth * 4f));
            }
        }

        return prox * boost;
    }

    void SampleRainShadowColumn(SN.Vector3 dir, ref MoistureColumn column)
    {
        if (_config == null)
            return;

        float strength = Math.Clamp(_config.RainShadowStrength, 0f, 1.5f);
        float ridge = Math.Max(0f, _config.RidgeStrength);
        bool hasMountains = _config.MountainRanges is { Length: > 0 };
        if (strength <= 1e-4f || (ridge <= 1e-4f && _ridgeNoise == null && !hasMountains))
            return;

        // Prevailing wind along +X in tangent space (constant planet wind for bake cost).
        var wind = SN.Vector3.Normalize(new SN.Vector3(1f, 0.15f, 0.35f));
        // Project wind onto tangent plane at dir.
        float along = SN.Vector3.Dot(wind, dir);
        var windTan = wind - dir * along;
        if (windTan.LengthSquared() < 1e-8f)
            windTan = SN.Vector3.Normalize(SN.Vector3.Cross(dir, SN.Vector3.UnitY));
        else
            windTan = SN.Vector3.Normalize(windTan);

        float width = Math.Clamp(_config.RainShadowWidth, 0.02f, 0.5f);
        float step = Math.Clamp(width * 0.12f, 0.006f, 0.04f);
        column.HasShadow = true;
        column.Here = SampleOrographicColumn(dir);
        column.Up = SampleOrographicColumn(SN.Vector3.Normalize(dir - windTan * step));
        column.Down = SampleOrographicColumn(SN.Vector3.Normalize(dir + windTan * step));
    }

    float RainShadow(in MoistureColumn column, float altitude)
    {
        if (!column.HasShadow || _config == null)
            return 0f;

        float strength = Math.Clamp(_config.RainShadowStrength, 0f, 1.5f);
        float ridge = Math.Max(0f, _config.RidgeStrength);
        float width = Math.Clamp(_config.RainShadowWidth, 0.02f, 0.5f);
        float hHere = RoughOrographicHeight(column.Here, altitude);
        float hUp = RoughOrographicHeight(column.Up, altitude);
        float hDown = RoughOrographicHeight(column.Down, altitude);

        // Lee side: downhill along wind (hUp > hHere > hDown) with a ridge or MountainRange nearby.
        float drop = Math.Clamp((hUp - hDown) * 0.5f, 0f, 1f);
        float ridgePresence = Math.Clamp(MathF.Max(ridge * 0.35f + hHere * 0.65f, column.Here.Mountain), 0f, 1f);
        // Wider authored shadows stretch the lee influence gently.
        float widthScale = Math.Clamp(0.65f + width * 2.5f, 0.65f, 1.6f);
        return drop * ridgePresence * strength * widthScale;
    }

    bool UsesRidgeField => _ridgeNoise != null && _config != null && _config.RidgeStrength > 0f;

    OrographicColumn SampleOrographicColumn(SN.Vector3 dir)
    {
        OrographicColumn column = default;
        if (UsesRidgeField)
        {
            float r = Math.Clamp(_ridgeNoise!.Sample3D(
                dir.X * _config!.Radius,
                dir.Y * _config.Radius,
                dir.Z * _config.Radius), 0f, 1f);
            column.Field = r * Math.Clamp(_config.RidgeStrength, 0f, 2f) * 0.5f;
        }
        else
        {
            // Fallback: large-scale moisture noise as a stand-in ridge field.
            float n = _moistNoise.Noise3D(dir.X * 1.7f, dir.Y * 1.7f, dir.Z * 1.7f);
            column.Field = (n * 0.5f + 0.5f) * 0.5f;
        }

        if (_config?.MountainRanges is { Length: > 0 })
            column.Mountain = PlanetSurfaceUtility.SampleMountainRangeRidgeMask(_config, dir);
        return column;
    }

    float RoughOrographicHeight(in OrographicColumn column, float altitude)
    {
        float h = altitude >= 0f ? altitude : 0.45f;
        h = Math.Clamp(h * (UsesRidgeField ? 0.35f : 0.5f) + column.Field, 0f, 1f);
        return column.Mountain > h ? column.Mountain : h;
    }
    float SampleLatitudeBandBias(SN.Vector3 dir, bool wantTemp)
    {
        var bands = _config?.LatitudeBands;
        if (bands == null || bands.Length == 0)
            return 0f;

        float lat = Math.Clamp(dir.Y, -1f, 1f);
        float bestW = float.MaxValue;
        int best = -1;
        for (int i = 0; i < bands.Length; i++)
        {
            var b = bands[i];
            if (lat < b.MinLatitude || lat > b.MaxLatitude)
                continue;
            float w = b.MaxLatitude - b.MinLatitude;
            if (w < bestW)
            {
                bestW = w;
                best = i;
            }
        }
        if (best < 0)
            return 0f;
        return wantTemp ? bands[best].TemperatureBias : bands[best].MoistureBias;
    }

    static bool IsSnowNamedBiome(BiomeDefinition biome)
        => string.Equals(biome.Name, "Ice", StringComparison.OrdinalIgnoreCase)
           || string.Equals(biome.Name, "Tundra", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Snow textures must not win temperate land. Ice stays polar; tundra may also
    /// appear on high peaks. Cubemap altitude is biased to ~0.5 at sea level, so
    /// a wide Tundra/Ice climate box otherwise paints the whole crust white.
    /// </summary>
    static float SnowBiomeLatitudePenalty(BiomeDefinition biome, SN.Vector3 sphereDir, float altitude)
    {
        if (!IsSnowNamedBiome(biome))
            return 0f;

        // |Y| 0.86 ≈ 59° — below that, snow biomes must not win.
        float polar = Math.Clamp((MathF.Abs(sphereDir.Y) - 0.86f) / 0.10f, 0f, 1f);
        bool isTundra = string.Equals(biome.Name, "Tundra", StringComparison.OrdinalIgnoreCase);
        float alpine = isTundra && altitude >= 0.90f ? Math.Clamp((altitude - 0.88f) / 0.10f, 0f, 1f) : 0f;
        float allow = MathF.Max(polar, alpine);
        return (1f - allow) * 3.5f;
    }

    float IceSheetDistanceScale(BiomeDefinition biome, float temperature, float altitude, SN.Vector3 sphereDir)
    {
        var sheets = _config?.IceSheets;
        if (sheets == null || sheets.Length == 0)
            return 1f;

        float polar = Math.Clamp((MathF.Abs(sphereDir.Y) - 0.86f) / 0.10f, 0f, 1f);
        if (polar <= 0.02f)
            return 1f;

        bool isIce = string.Equals(biome.Name, "Ice", StringComparison.OrdinalIgnoreCase);
        float best = 1f;
        for (int i = 0; i < sheets.Length; i++)
        {
            var s = sheets[i];
            if (temperature > s.MaxTemperature)
                continue;
            float coverage = Math.Clamp(s.Coverage, 0.05f, 1f);
            float cold = Math.Clamp((s.MaxTemperature - temperature) / Math.Max(0.05f, s.MaxTemperature), 0f, 1f);
            float weight = cold * coverage * polar;
            if (altitude >= 0f && altitude > 0.55f)
                weight *= 0.65f;

            if (isIce)
                best = Math.Min(best, 1f - weight * 0.75f);
            else if (biome.SpawnWater || string.Equals(biome.Name, "Ocean", StringComparison.OrdinalIgnoreCase))
                best = Math.Min(best, 1f + weight * 0.35f);
        }
        return Math.Clamp(best, 0.2f, 1.6f);
    }

    float WetlandDistanceScale(BiomeDefinition biome, float moisture, float altitude)
    {
        var wetlands = _config?.Wetlands;
        if (wetlands == null || wetlands.Length == 0)
            return 1f;

        for (int i = 0; i < wetlands.Length; i++)
        {
            var w = wetlands[i];
            bool match = string.IsNullOrWhiteSpace(w.TargetBiome)
                ? string.Equals(biome.Name, "Wetlands", StringComparison.OrdinalIgnoreCase)
                : string.Equals(biome.Name, w.TargetBiome, StringComparison.OrdinalIgnoreCase);
            if (!match)
                continue;
            if (altitude >= 0f && altitude > 0.45f)
                return 1f;
            float moistNeed = Math.Clamp(0.55f + w.MoistureBoost * 0.5f, 0.4f, 0.95f);
            if (moisture < moistNeed)
                return 1.15f;
            return 0.82f;
        }
        return 1f;
    }

    float SampleWetlandMoistureBoost(SN.Vector3 dir, float altitude)
    {
        var wetlands = _config?.Wetlands;
        if (wetlands == null || wetlands.Length == 0)
            return 0f;

        float boost = 0f;
        for (int i = 0; i < wetlands.Length; i++)
        {
            float m = Math.Clamp(wetlands[i].MoistureBoost, 0f, 1f);
            if (m <= 1e-4f) continue;
            float lowland = altitude < 0f ? 0.7f : Math.Clamp(1f - altitude * 1.6f, 0f, 1f);
            float n = 0.5f + 0.5f * _moistNoise.Noise3D(
                dir.X * 5.1f + i * 11f, dir.Y * 5.1f, dir.Z * 5.1f - i);
            boost = MathF.Max(boost, m * lowland * (0.55f + 0.45f * n));
        }
        return boost;
    }
}
