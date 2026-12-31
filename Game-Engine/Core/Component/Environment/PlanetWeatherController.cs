#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Planet;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

public enum PlanetWeatherState
{
    Clear,
    Cloudy,
    Rain,
    Snow,
    Storm
}

[ComponentCategory("Environment")]
[Require(typeof(PlanetTerrain))]
public sealed class PlanetWeatherController : Behavior
{
    [Persist] public bool EnableWeather { get; set; } = false;
    [Persist] public float UpdateIntervalSeconds { get; set; } = 0.3f;
    /// <summary>
    /// When true, locks weather to Snow so winter coverage / snowfall 
    /// Leave off for normal seasonal weather selection.
    /// </summary>
    [Persist] public bool ForceSnowWeather { get; set; } = false;
    [Persist] public float StateBlendSpeed { get; set; } = 0.65f;
    [Persist] public float PrecipitationHeight { get; set; } = 12f;
    [Persist] public float PrecipitationArea { get; set; } = 20f;
    [Persist] public int PrecipitationLayers { get; set; } = 3;
    [Persist] public float PrecipitationLayerSpacing { get; set; } = 22f;
    [Persist] public bool EnablePrecipitationVisibilityPolling { get; set; } = true;
    [Persist] public float PrecipitationVisibilityPollIntervalSeconds { get; set; } = 0.2f;
    [Persist] public float PrecipitationVisibilityMaxDistance { get; set; } = 220f;
    [Persist] public float PrecipitationVisibilityFovPaddingDegrees { get; set; } = 20f;
    [Persist] public float PrecipitationHiddenClearDelaySeconds { get; set; } = 0.8f;
    [Persist] public bool UsePrecipitationPerformanceBudget { get; set; } = true;
    [Persist] public int MaxActivePrecipitationLayers { get; set; } = 1;
    [Persist] public int RainMaxParticlesPerLayer { get; set; } = 2200;
    [Persist] public int SnowMaxParticlesPerLayer { get; set; } = 1100;
    [Persist] public float RainEmissionRatePerLayer { get; set; } = 480f;
    [Persist] public float SnowEmissionRatePerLayer { get; set; } = 140f;
    [Persist] public float RainLifetimeSeconds { get; set; } = 2.2f;
    [Persist] public float SnowLifetimeSeconds { get; set; } = 8f;
    [Persist] public bool DisableSurfaceHitForWeatherPrecipitation { get; set; } = true;
    /// <summary>When true, weather fog also enables spherical volumetric fog &amp; sun shafts.</summary>
    [Persist] public bool DriveVolumetricFog { get; set; } = false;
    [Persist] public bool OverrideEmitterParams { get; set; } = false;
    [Persist] public float MinStateHoldSeconds { get; set; } = 6f;
    [Persist] public float RainStateHoldSeconds { get; set; } = 16f;
    [Persist] public float SnowStateHoldSeconds { get; set; } = 10f;
    [Persist] public float StormWindBoost { get; set; } = 1.65f;
    [Persist] public bool DriveAtmosphere { get; set; } = true;
    [Persist] public bool DriveAtmosphereLighting { get; set; } = false;
    [Persist] public bool DrivePostProcessFog { get; set; } = false;
    [Persist] public bool DriveWind { get; set; } = true;
    [Persist] public float AtmosphereCloudInfluence { get; set; } = 0.85f;
    [Persist] public float AtmosphereLightingInfluence { get; set; } = 0.65f;
    [Persist] public bool EnableDiagnostics { get; set; } = false;
    [Persist] public float BoundaryTransitionWarnDelta { get; set; } = 0.6f;

    public PlanetWeatherState CurrentState { get; private set; } = PlanetWeatherState.Clear;
    public float StateBlend { get; private set; }
    public float RainIntensity { get; private set; }
    public float SnowIntensity { get; private set; }
    public float Cloudiness { get; private set; }
    public float Wetness { get; private set; }
    public float SnowCoverage { get; private set; }
    /// <summary>0 = peak summer, 1 = peak winter (from SeasonPhase + season clock).</summary>
    public float Winterness { get; private set; }
    public string DominantBiomeName { get; private set; } = "Unknown";
    public float DominantBiomeWeight { get; private set; }

    PlanetTerrain? _terrain;
    PlanetAtmosphere? _atmo;
    PostProcessVolume? _post;
    PlanetVegetationSystem? _vegetation;
    readonly List<ParticleEmitter> _precipEmitters = new();
    readonly List<GameObject> _precipObjects = new();
    Camera? _cachedCamera;
    float _updateAccum;
    float _precipVisibilityAccum;
    float _precipHiddenAccum;
    float _seasonT;
    float _stateHoldUntil;
    bool _precipitationVisible = true;
    string _lastDominantBiomeName = "";
    float _lastDominantBiomeWeight;
    bool _effectsApplied;
    bool _capturedAtmosphere;
    bool _capturedPost;
    bool _capturedWind;
    float _baseAtmoAmbient;
    float _baseAtmoSunIntensity;
    bool _baseAtmoEnableClouds;
    float _baseAtmoCloudCoverage;
    float _baseAtmoCloudDensity;
    float _baseAtmoCloudSpeed;
    bool _basePostFogEnabled;
    SN.Vector3 _basePostFogColor = new(0.6f, 0.65f, 0.72f);
    float _basePostFogDensity;
    float _basePostFogStart;
    float _basePostFogEnd;
    bool _basePostVolFogEnabled;
    float _basePostVolFogDensity;

    // track cam motion for rain LOD; emitter dirty checks read live props.
    SN.Vector3 _lastPrecipCamPos = new(float.NaN);
    bool _precipCamMoving;
    PlanetWeatherState _lastPrecipState = (PlanetWeatherState)(-1);
    float _basePostVolFogMaxDistance;
    float _baseWindAmplitude;
    float _baseWindGustiness;
    float _baseWindTurbulenceFrequency;
    float _cachedColdness = 0.5f;
    float _cachedGrowthMul = 1f;
    float _cachedWindBias = 1f;

    public override void Awake()
    {
        _terrain = GetComponent<PlanetTerrain>();
        _atmo = gameObject?.Behaviors.OfType<PlanetAtmosphere>().FirstOrDefault();
        _vegetation = gameObject?.Behaviors.OfType<PlanetVegetationSystem>().FirstOrDefault();
    }

    public override void OnEnable()
    {
        _effectsApplied = false;
        _updateAccum = 0f;
        _precipVisibilityAccum = 0f;
        _precipHiddenAccum = 0f;
        _precipitationVisible = true;
        _stateHoldUntil = 0f;
        CaptureBaselines();
    }

    public override void OnDisable()
    {
        RestoreBaselines();
    }

    public override void Update()
    {
        float frameDt = Math.Max(0f, (float)Time.deltaTime);
        if (frameDt <= 1e-6f)
            frameDt = 1f / 60f;
        if (!EnableWeather || _terrain == null || _terrain.Config == null || !_terrain.IsActiveAndEnabled)
        {
            if (_effectsApplied)
                RestoreBaselines();
            SnowCoverage = 0f;
            SnowIntensity = 0f;
            Wetness = 0f;
            RainIntensity = 0f;
            BiomeWeatherRuntime.SnowCoverage = 0f;
            BiomeWeatherRuntime.SnowIntensity = 0f;
            BiomeWeatherRuntime.Wetness = 0f;
            SetPrecipEmittersActive(false, clearParticles: true);
            return;
        }

        // Distant planets in a multi-planet solar system must not run weather emitters or overwrite
        // the active planet's PostProcessVolume / BiomeWeatherRuntime.
        if (_terrain.Config.CameraIsFarFromPlanet)
        {
            if (_effectsApplied)
            {
                RestoreBaselines();
                SetPrecipEmittersActive(false, clearParticles: true);
            }
            return;
        }

        if (!_effectsApplied)
            CaptureBaselines();

        if (ForceSnowWeather)
        {
            CurrentState = PlanetWeatherState.Snow;
            StateBlend = 1f;
            // Keep coverage pinned every frame so vegetation/terrain cannot lag at 0.
            SnowCoverage = Math.Max(SnowCoverage, 0.95f);
            SnowIntensity = 1f;
            _stateHoldUntil = Time.time + GetStateHoldDuration(PlanetWeatherState.Snow);
        }

        PollPrecipitationVisibility(frameDt);

        // Wetness/snow + vegetation uniforms must track live weather every frame —
        // StepWeather only runs on UpdateIntervalSeconds.
        ApplyHeldWeatherIntensities(frameDt, _cachedColdness, _cachedGrowthMul);
        ApplyVegetationCoupling(_cachedGrowthMul, _cachedWindBias);

        _updateAccum += frameDt;
        if (_updateAccum >= Math.Max(0.05f, UpdateIntervalSeconds))
        {
            _updateAccum = 0f;
            StepWeather();
        }
    }

    public override void LateUpdate()
    {
        if (!EnableWeather || _terrain == null || _terrain.Config == null || !_terrain.IsActiveAndEnabled)
            return;

        // Player/camera Update has completed, so the precipitation volume follows
        // the current frame's eye instead of trailing by one behavior tick.
        ApplyPrecipitation(ResolveCameraPosition());
    }

    public override void OnDestroy()
    {
        RestoreBaselines();
        for (int i = 0; i < _precipObjects.Count; i++)
        {
            _precipObjects[i].RemoveFromParent();
        }
        _precipObjects.Clear();
        _precipEmitters.Clear();
    }

    void StepWeather()
    {
        var cfg = _terrain!.Config!;
        var camPos = ResolveCameraPosition();
        if (!_terrain.TryGetBiomeBlendsAtWorldPos(camPos, out var blends) || blends.Length == 0)
        {
            ApplyHeldWeatherIntensities(Math.Max(UpdateIntervalSeconds, 0.05f), 0.5f, 1f);
            ApplyVegetationCoupling(1f, 1f);
            return;
        }

        float avgRain = 0f, avgSnow = 0f, avgStorm = 0f, avgWindBias = 1f, avgCloudBias = 1f, avgFogBias = 1f;
        float avgTempCenter = 0.5f, growthMul = 1f;
        for (int i = 0; i < blends.Length; i++)
        {
            var b = blends[i].Biome;
            float w = blends[i].Weight;
            avgRain += b.RainChance * w;
            avgSnow += b.SnowChance * w;
            avgStorm += b.StormChance * w;
            avgWindBias += (b.WindBias - 1f) * w;
            avgCloudBias += (b.CloudCoverageBias - 1f) * w;
            avgFogBias += (b.FogDensityBias - 1f) * w;
            avgTempCenter += (((b.MinTemperature + b.MaxTemperature) * 0.5f) - 0.5f) * w;
            growthMul += (b.SeasonalGrowthMultiplier - 1f) * w;
        }
        DominantBiomeName = blends[0].Biome.Name;
        DominantBiomeWeight = blends[0].Weight;
        ValidateBoundaryTransition();

        _seasonT += Math.Max(0.05f, UpdateIntervalSeconds) / Math.Max(60f, cfg.SeasonLengthMinutes * 60f);
        if (_seasonT > 1f) _seasonT -= 1f;
        float seasonPhase = cfg.SeasonPhase;
        // 1 = peak summer warmth, 0 = peak winter. SeasonPhase offsets the year clock.
        float summerFactor = 0.5f + 0.5f * MathF.Sin((_seasonT + seasonPhase) * MathF.Tau);
        float winterness = 1f - summerFactor;
        Winterness = winterness;

        float climateWet = Math.Clamp((avgRain + avgSnow * 0.5f + avgStorm) * cfg.GlobalWeatherIntensity, 0f, 1f);
        // Winter cools temperate biomes enough for snow without locking summer into permanent ice.
        float coldness = Math.Clamp(1f - avgTempCenter + winterness * 0.38f, 0f, 1f);
        _cachedColdness = coldness;
        _cachedGrowthMul = growthMul;
        _cachedWindBias = avgWindBias;
        float stormPreference = Math.Clamp(avgStorm * (0.55f + climateWet * 0.5f), 0f, 0.35f);
        float rainWindow = Math.Clamp(avgRain * Math.Clamp(0.55f + climateWet * 0.5f, 0.5f, 1f), 0.12f, 0.7f);

        // Summer: only naturally snowy/cold biomes. Winter: temperate biomes with any snow affinity can snow.
        float effectiveSnow = avgSnow;
        if (winterness > 0.42f && avgSnow >= 0.02f && avgTempCenter < 0.72f)
            effectiveSnow = Math.Max(avgSnow, 0.05f + winterness * 0.18f);
        if (winterness > 0.55f && avgSnow >= 0.01f && avgTempCenter < 0.65f)
            effectiveSnow = Math.Max(effectiveSnow, 0.10f * winterness);

        float snowWindow = 0f;
        if (effectiveSnow > 0.08f && coldness > 0.48f)
        {
            float winterBoost = 0.55f + winterness * 0.95f;
            snowWindow = Math.Clamp(
                effectiveSnow * coldness * Math.Max(0.35f, climateWet) * winterBoost,
                0f,
                0.55f);
        }

        // Deep winter: prefer snow over rain when the biome can support it.
        if (winterness > 0.62f && coldness > 0.5f && effectiveSnow > 0.08f)
        {
            rainWindow *= Math.Clamp(1f - winterness * 0.6f, 0.25f, 1f);
            snowWindow = Math.Max(snowWindow, 0.2f + winterness * 0.22f);
        }

        float choice = Noise01(cfg.WeatherSeed, Time.time * 0.12f + avgTempCenter * 2.2f + summerFactor * 1.1f);
        PlanetWeatherState target = PlanetWeatherState.Clear;
        if (ForceSnowWeather || (winterness > 0.78f && coldness > 0.55f && effectiveSnow > 0.08f
                                 && choice < 0.72f))
        {
            // Peak winter (or forced): strongly lean Snow so coverage actually appears in Play.
            target = PlanetWeatherState.Snow;
        }
        else if (choice < stormPreference)
            target = PlanetWeatherState.Storm;
        else if (choice < stormPreference + rainWindow)
            target = PlanetWeatherState.Rain;
        else if (choice < stormPreference + rainWindow + snowWindow)
            target = PlanetWeatherState.Snow;
        else if (choice < 0.58f + avgCloudBias * 0.14f)
            target = PlanetWeatherState.Cloudy;

        float now = Time.time;
        if (ForceSnowWeather)
        {
            if (CurrentState != PlanetWeatherState.Snow)
            {
                CurrentState = PlanetWeatherState.Snow;
                StateBlend = 0f;
                SnowCoverage = Math.Max(SnowCoverage, 0.85f);
            }
            _stateHoldUntil = now + GetStateHoldDuration(PlanetWeatherState.Snow);
        }
        else if (now >= _stateHoldUntil && target != CurrentState)
        {
            CurrentState = target;
            _stateHoldUntil = now + GetStateHoldDuration(target);
            StateBlend = 0f;
            CascadedShadowMap.ForceFullUpdateFrames = Math.Max(CascadedShadowMap.ForceFullUpdateFrames, 3);
            if (CurrentState is PlanetWeatherState.Rain or PlanetWeatherState.Storm)
                Wetness = Math.Max(Wetness, 0.9f);
            if (CurrentState == PlanetWeatherState.Snow)
                SnowCoverage = Math.Max(SnowCoverage, 0.85f);
        }

        float dt = Math.Max(UpdateIntervalSeconds, 0.05f);
        float blendRate = Math.Max(0.05f, StateBlendSpeed);
        StateBlend = Math.Clamp(StateBlend + blendRate * dt, 0f, 1f);

        ApplyHeldWeatherIntensities(dt, coldness, growthMul);

        bool submerged = UnderwaterQuery.AnyPlayerPlanetSubmerged();
        if (DriveAtmosphere) ApplyAtmosphere(avgCloudBias, submerged);
        if (DriveWind) ApplyWind(cfg, avgWindBias);
        ApplyPostFog(avgFogBias, submerged);
        ApplyVegetationCoupling(growthMul, avgWindBias);
    }

    void ApplyHeldWeatherIntensities(float dt, float coldness, float growthMul)
    {
        bool raining = CurrentState is PlanetWeatherState.Rain or PlanetWeatherState.Storm;
        bool snowing = CurrentState == PlanetWeatherState.Snow;
        float rainTarget = raining ? 1f : 0f;
        float snowTarget = snowing ? 1f : 0f;
        RainIntensity = raining ? 1f : Damp(RainIntensity, rainTarget, 5.5f, dt);
        SnowIntensity = snowing ? 1f : Damp(SnowIntensity, snowTarget, 5.5f, dt);
        Cloudiness = Damp(Cloudiness, CurrentState == PlanetWeatherState.Clear ? 0.25f : (CurrentState == PlanetWeatherState.Cloudy ? 0.55f : 0.88f), 2.6f, dt);
        Wetness = raining
            ? Math.Max(Wetness, 0.9f)
            : Damp(Wetness, 0f, 0.7f, dt);
        SnowCoverage = snowing
            ? Math.Max(SnowCoverage, 0.85f)
            : Damp(SnowCoverage, 0f, 0.45f * Math.Max(0.35f, growthMul), dt);
        _ = coldness;
    }

    void ApplyAtmosphere(float cloudBias, bool submerged = false)
    {
        _atmo ??= gameObject?.Behaviors.OfType<PlanetAtmosphere>().FirstOrDefault();
        if (_atmo == null) return;

        float cloudInf = Math.Clamp(AtmosphereCloudInfluence, 0f, 1.5f);
        float lightInf = Math.Clamp(AtmosphereLightingInfluence, 0f, 1.5f);
        float weatherCloud = Math.Clamp(Cloudiness * cloudInf * Math.Max(0.4f, cloudBias), 0f, 1f);
        float precip = Math.Clamp(RainIntensity * 0.8f + SnowIntensity * 0.6f, 0f, 1f);

        _atmo.EnableClouds = _baseAtmoEnableClouds || weatherCloud > 0.05f;
        float covTarget = Math.Clamp(_baseAtmoCloudCoverage + weatherCloud * 0.55f, 0f, 0.98f);
        float denTarget = Math.Clamp(_baseAtmoCloudDensity + weatherCloud * 0.42f, 0.05f, 1.75f);
        // Slow cloud damping — fast steps looked like strobing when paired with day/night.
        float cloudDt = Math.Max(UpdateIntervalSeconds, 0.05f);
        _atmo.CloudCoverage = Damp(_atmo.CloudCoverage, covTarget, 0.85f, cloudDt);
        _atmo.CloudDensity = Damp(_atmo.CloudDensity, denTarget, 0.75f, cloudDt);
        _atmo.CloudSpeed = Math.Clamp(_baseAtmoCloudSpeed + precip * 0.035f, 0.005f, 0.16f);

        // Day/night owns SunIntensity/Ambient every frame. Writing them here caused
        // lightning-like flicker (weather step snaps/damps, then day-night overwrites).
        bool dayNightOwnsLighting = _atmo.EnableDayNightCycle
            && (_atmo.AutoAdjustSunIntensity || _atmo.AutoAdjustAmbient);
        if (DriveAtmosphereLighting && !submerged && !dayNightOwnsLighting)
        {
            float sunMul = 1f - (weatherCloud * 0.35f + precip * 0.12f) * lightInf;
            float sunTarget = Math.Clamp(_baseAtmoSunIntensity * sunMul, _baseAtmoSunIntensity * 0.45f, _baseAtmoSunIntensity * 1.05f);
            float ambientTarget = Math.Clamp(_baseAtmoAmbient + weatherCloud * 0.03f * lightInf, 0.08f, 0.40f);
            _atmo.SunIntensity = Damp(_atmo.SunIntensity, sunTarget, 1.2f, cloudDt);
            _atmo.Ambient = Damp(_atmo.Ambient, ambientTarget, 1.2f, cloudDt);
        }
        // else: leave SunIntensity/Ambient alone (day/night or authoring values).
        _effectsApplied = true;
    }

    void ApplyWind(PlanetConfig cfg, float biomeWindBias)
    {
        // Keep Amplitude in a light-breeze band. Storm used to push this into gale
        // territory, then shaders multiplied by 10–12 and shredded foliage.
        float targetMul = Math.Clamp(
            cfg.GlobalWindMultiplier * Math.Clamp(biomeWindBias, 0.5f, 1.35f)
            * (CurrentState == PlanetWeatherState.Storm ? Math.Clamp(StormWindBoost, 1f, 1.25f) : 1f),
            0.4f,
            1.25f);
        WindSystem.Amplitude = Damp(WindSystem.Amplitude, 0.045f * targetMul, 1.7f, UpdateIntervalSeconds);
        WindSystem.Gustiness = Damp(WindSystem.Gustiness, 0.18f + targetMul * 0.1f, 1.4f, UpdateIntervalSeconds);
        WindSystem.TurbulenceFrequency = Damp(WindSystem.TurbulenceFrequency, 0.55f + targetMul * 0.2f, 1.2f, UpdateIntervalSeconds);
        _effectsApplied = true;
    }

    void ApplyPostFog(float fogBias, bool submerged = false)
    {
        if (!DrivePostProcessFog) return;
        _post ??= PostProcessVolume.GetActive();
        if (_post == null) return;

        if (submerged)
        {
            if (_capturedPost)
            {
                _post.FogEnabled = _basePostFogEnabled;
                _post.FogColor = _basePostFogColor;
                _post.FogDensity = _basePostFogDensity;
                _post.FogStart = _basePostFogStart;
                _post.FogEnd = _basePostFogEnd;
                _post.VolumetricFogEnabled = _basePostVolFogEnabled;
                _post.VolumetricFogDensity = _basePostVolFogDensity;
                _post.VolumetricFogMaxDistance = _basePostVolFogMaxDistance;
            }
            return;
        }

        float fogDt = Math.Max(UpdateIntervalSeconds, 0.05f);
        // Clear must release weather fog. Leaving FogEnabled forced on with a
        // cloudiness-driven density made clear→haze transitions look like broken
        // shadow bands on the crust.
        if (CurrentState == PlanetWeatherState.Clear)
        {
            if (_capturedPost)
            {
                _post.FogEnabled = _basePostFogEnabled;
                _post.FogColor = new SN.Vector3(
                    Damp(_post.FogColor.X, _basePostFogColor.X, 1.4f, fogDt),
                    Damp(_post.FogColor.Y, _basePostFogColor.Y, 1.4f, fogDt),
                    Damp(_post.FogColor.Z, _basePostFogColor.Z, 1.4f, fogDt));
                _post.FogDensity = Damp(_post.FogDensity, _basePostFogDensity, 1.1f, fogDt);
                _post.FogStart = Damp(_post.FogStart, _basePostFogStart, 1.1f, fogDt);
                _post.FogEnd = Damp(_post.FogEnd, _basePostFogEnd, 1.1f, fogDt);
                _post.VolumetricFogEnabled = _basePostVolFogEnabled;
                _post.VolumetricFogDensity = Damp(_post.VolumetricFogDensity, _basePostVolFogDensity, 1.1f, fogDt);
                _post.VolumetricFogMaxDistance = Damp(_post.VolumetricFogMaxDistance, _basePostVolFogMaxDistance, 1.1f, fogDt);
            }
            else
            {
                _post.FogEnabled = _post.FogDensity > 0.0015f;
                _post.FogDensity = Damp(_post.FogDensity, 0.0008f, 1.1f, fogDt);
                _post.FogEnd = Damp(_post.FogEnd, 420f, 1.1f, fogDt);
                _post.VolumetricFogEnabled = false;
            }
            _effectsApplied = true;
            return;
        }

        var camPos = ResolveCameraPosition();
        var planetUp = ResolvePlanetUp(camPos);
        var sunDir = ResolveSunDirection();
        float sunElev = SN.Vector3.Dot(planetUp, sunDir);
        float atmoAmbient = _atmo != null ? _atmo.Ambient : 0.25f;
        var targetFogColor = ComputeWeatherFogColor(CurrentState, sunElev, atmoAmbient);

        bool wasFogOff = !_post.FogEnabled;
        _post.FogEnabled = true;
        _post.FogColor = wasFogOff
            ? targetFogColor
            : new SN.Vector3(
                Damp(_post.FogColor.X, targetFogColor.X, 2.2f, fogDt),
                Damp(_post.FogColor.Y, targetFogColor.Y, 2.2f, fogDt),
                Damp(_post.FogColor.Z, targetFogColor.Z, 2.2f, fogDt));

        // Keep weather haze soft and atmospheric — heavy density from 8 m painted
        // hillsides as solid bright cutouts against the sky.
        float nightSoften = 0.65f + 0.35f * Smooth01(-0.18f, 0.22f, sunElev);
        float fogTarget = Math.Clamp((0.0010f + Cloudiness * 0.0040f * fogBias) * nightSoften, 0.0004f, 0.0095f);
        float fogStartTarget = Math.Clamp(42f - Cloudiness * 18f, 22f, 44f);
        float fogEndTarget = Math.Clamp(540f - Cloudiness * 180f, 260f, 540f);
        // Damp fog instead of snapping every weather step (looked like flash strobing).
        _post.FogDensity = Damp(_post.FogDensity, fogTarget, 0.9f, fogDt);
        _post.FogStart = Damp(_post.FogStart, fogStartTarget, 1.2f, fogDt);
        _post.FogEnd = Damp(_post.FogEnd, fogEndTarget, 0.9f, fogDt);
        // Weather haze defaults to distance fog only; users can opt into spherical
        // volumetric fog & sun shafts via DriveVolumetricFog.
        _post.VolumetricFogEnabled = DriveVolumetricFog;
        _post.VolumetricFogDensity = Math.Clamp(_post.FogDensity * 0.45f, 0.0004f, 0.01f);
        _post.VolumetricFogMaxDistance = Math.Clamp(360f - Cloudiness * 100f, 120f, 360f);
        _effectsApplied = true;
    }

    SN.Vector3 ResolveSunDirection()
    {
        _atmo ??= gameObject?.Behaviors.OfType<PlanetAtmosphere>().FirstOrDefault();
        if (_atmo != null)
        {
            if (_atmo.UseDirectionalLight)
            {
                foreach (var l in SceneQuery.FindBehaviors<Light>())
                {
                    if (l.IsActiveAndEnabled && l.Type == LightType.Directional && l.gameObject != null)
                    {
                        var w = TransformUtil.WorldFromTransform(l.gameObject.Transform);
                        var fwd = new SN.Vector3(w.M13, w.M23, w.M33);
                        if (fwd.LengthSquared() > 1e-6f)
                            return SN.Vector3.Normalize(fwd);
                    }
                }
            }
            var dir = new SN.Vector3(_atmo.SunDirectionX, _atmo.SunDirectionY, _atmo.SunDirectionZ);
            if (dir.LengthSquared() > 1e-6f)
                return SN.Vector3.Normalize(dir);
        }
        return SN.Vector3.Normalize(new SN.Vector3(0.20f, 0.82f, 0.53f));
    }

    /// <summary>
    /// Time-of-day weather fog tint for the camera's local solar elevation on the planet.
    /// Prevents bright daytime white-grey fog from glowing against a dark starry night sky.
    /// </summary>
    internal static SN.Vector3 ComputeWeatherFogColor(PlanetWeatherState state, float sunElevation, float ambient)
    {
        var dayColor = state switch
        {
            PlanetWeatherState.Snow => new SN.Vector3(0.60f, 0.65f, 0.72f),
            PlanetWeatherState.Storm => new SN.Vector3(0.38f, 0.42f, 0.48f),
            PlanetWeatherState.Rain => new SN.Vector3(0.46f, 0.50f, 0.56f),
            _ => new SN.Vector3(0.54f, 0.58f, 0.64f)
        };

        float nightScale = Math.Clamp(ambient * 0.22f, 0.014f, 0.045f);
        var nightColor = new SN.Vector3(nightScale * 0.65f, nightScale * 0.85f, nightScale * 1.35f);
        var duskColor = new SN.Vector3(0.22f, 0.16f, 0.18f);

        float dayT = Smooth01(-0.14f, 0.26f, sunElevation);
        float twilight = Smooth01(-0.22f, -0.02f, sunElevation) * (1f - Smooth01(0.02f, 0.28f, sunElevation));
        var baseCol = SN.Vector3.Lerp(nightColor, dayColor, dayT);
        return SN.Vector3.Lerp(baseCol, duskColor, twilight * 0.45f);
    }

    static float Smooth01(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / MathF.Max(1e-5f, edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    void ApplyPrecipitation(SN.Vector3 cameraPos)
    {
        bool emitRain = CurrentState is PlanetWeatherState.Rain or PlanetWeatherState.Storm;
        bool emitSnow = CurrentState == PlanetWeatherState.Snow;
        float effectiveRain = emitRain ? Math.Max(RainIntensity, 0.45f) : RainIntensity;
        float effectiveSnow = emitSnow ? Math.Max(SnowIntensity, 0.35f) : SnowIntensity;
        bool wantsPrecipitation = effectiveRain > 0.02f || effectiveSnow > 0.02f;

        if (!wantsPrecipitation)
        {
            _precipHiddenAccum += Math.Max(0.05f, UpdateIntervalSeconds);
            ClearPrecipitationFrustum();
            SetPrecipEmittersActive(false, clearParticles: _precipHiddenAccum >= Math.Max(0.1f, PrecipitationHiddenClearDelaySeconds));
            InvalidatePrecipDirty();
            return;
        }

        if (EnablePrecipitationVisibilityPolling && !_precipitationVisible)
        {
            _precipHiddenAccum += Math.Max(0.05f, UpdateIntervalSeconds);
            ClearPrecipitationFrustum();
            SetPrecipEmittersActive(false, clearParticles: _precipHiddenAccum >= Math.Max(0.1f, PrecipitationHiddenClearDelaySeconds));
            InvalidatePrecipDirty();
            return;
        }

        var cam = ResolveActiveCamera();
        if (cam != null && cam.TryGetWorldLookRay(out var lookOrigin, out _))
            cameraPos = lookOrigin;
        else if (TryGetCameraLook(out var fallbackPos, out _, out _, out _, out _)
                 && fallbackPos.LengthSquared() > 1e-6f)
            cameraPos = fallbackPos;

        // No rain/snow underground — emitters sit above the eye and were falling
        // through cave roofs and dug tunnels.
        if (IsPrecipitationSheltered(cameraPos))
        {
            _precipHiddenAccum += Math.Max(0.05f, UpdateIntervalSeconds);
            ClearPrecipitationFrustum();
            SetPrecipEmittersActive(false, clearParticles: true);
            InvalidatePrecipDirty();
            return;
        }

        _precipHiddenAccum = 0f;
        EnsurePrecipEmitter();
        if (_precipObjects.Count == 0 || _precipEmitters.Count == 0) return;
        SetPrecipEmittersActive(true, clearParticles: false);

        int layerCount = Math.Min(_precipObjects.Count, _precipEmitters.Count);
        int activeLayerCap = Math.Max(1, MaxActivePrecipitationLayers);
        var planetUp = ResolvePlanetUp(cameraPos);

        if (!float.IsNaN(_lastPrecipCamPos.X))
            _precipCamMoving = SN.Vector3.DistanceSquared(cameraPos, _lastPrecipCamPos) > 0.35f * 0.35f;
        _lastPrecipCamPos = cameraPos;

        float lift = Math.Max(8f, PrecipitationHeight);
        if (emitSnow)
            lift = Math.Max(lift, 12f);

        // Full player-centered width (not camera-frustum-only). BoxSize is a full
        // diameter, so this gives at least 13 m coverage in every horizontal direction.
        float coverage = Math.Max(26f, PrecipitationArea * 1.35f);

        // harder rain caps while the camera/player is moving.
        float moveCapScale = (_precipCamMoving && emitRain) ? 0.55f : 1f;

        for (int i = 0; i < layerCount; i++)
        {
            var go = _precipObjects[i];
            var emitter = _precipEmitters[i];
            float layerH = lift + i * Math.Max(4f, PrecipitationLayerSpacing);
            var emitterWorld = cameraPos + planetUp * layerH;
            SceneGraphUtil.SetPositionWorld(go, emitterWorld);

            float layerFactor = 1f - (i / Math.Max(1f, layerCount - 1f)) * 0.28f;
            bool layerActive = i < activeLayerCap;
            if (!layerActive)
            {
                emitter.Stop();
                emitter.ClearCameraFrustumSpawn();
                if (emitter.Enabled)
                    emitter.SetEnabledSilent(false);
                continue;
            }

            if (!emitter.Enabled)
                emitter.SetEnabledSilent(true);

            emitter.ClearCameraFrustumSpawn();
            emitter.FollowEmitterMotion = true;
            // follow sync once here; ParticleEmitter.Update skips same-frame re-sync.
            emitter.SynchronizeFollowOrigin(emitterWorld);
            if (emitSnow)
            {
                if (emitter.Preset != ParticlePreset.Snow)
                    emitter.ApplyPreset(ParticlePreset.Snow);
                if (UsePrecipitationPerformanceBudget)
                {
                    ApplyPrecipEmitterBudget(
                        emitter,
                        Math.Max(250, (int)(RainSafeInt(SnowMaxParticlesPerLayer) * layerFactor * moveCapScale)),
                        Math.Max(5f, SnowEmissionRatePerLayer * (0.35f + effectiveSnow * 0.9f) * layerFactor * moveCapScale),
                        Math.Max(1.2f, SnowLifetimeSeconds),
                        new SN.Vector3(coverage, Math.Max(12f, PrecipitationHeight * 0.8f), coverage),
                        stretch: false,
                        stretchLen: 0f);
                }
                else if (OverrideEmitterParams)
                {
                    ApplyPrecipEmitterBudget(
                        emitter,
                        Math.Max(1000, (int)(1400 * layerFactor * moveCapScale)),
                        (35f + effectiveSnow * 140f) * layerFactor * moveCapScale,
                        emitter.Lifetime,
                        new SN.Vector3(PrecipitationArea * 1.1f, 0f, PrecipitationArea * 1.1f),
                        stretch: false,
                        stretchLen: 0f);
                }
                emitter.StopOnPlanetSurfaceHit = !DisableSurfaceHitForWeatherPrecipitation;
                emitter.Loop = true;
                emitter.Play();
            }
            else if (emitRain)
            {
                if (emitter.Preset != ParticlePreset.Rain)
                    emitter.ApplyPreset(ParticlePreset.Rain);
                if (UsePrecipitationPerformanceBudget)
                {
                    int maxP = Math.Max(350, (int)(RainSafeInt(RainMaxParticlesPerLayer) * layerFactor * moveCapScale));
                    // Moving hard-cap ~1200 particles on the primary layer.
                    if (_precipCamMoving)
                        maxP = Math.Min(maxP, Math.Max(350, (int)(1200 * layerFactor)));
                    ApplyPrecipEmitterBudget(
                        emitter,
                        maxP,
                        Math.Max(10f, RainEmissionRatePerLayer * (0.35f + effectiveRain * 0.9f) * layerFactor * moveCapScale),
                        Math.Max(0.8f, RainLifetimeSeconds),
                        new SN.Vector3(coverage, Math.Max(12f, PrecipitationHeight * 0.85f), coverage),
                        stretch: true,
                        stretchLen: 1.15f);
                }
                else if (OverrideEmitterParams)
                {
                    ApplyPrecipEmitterBudget(
                        emitter,
                        Math.Max(2000, (int)(2800 * layerFactor * moveCapScale)),
                        (90f + effectiveRain * 340f) * layerFactor * moveCapScale,
                        emitter.Lifetime,
                        new SN.Vector3(PrecipitationArea * 1.2f, 0f, PrecipitationArea * 1.2f),
                        stretch: false,
                        stretchLen: 0f);
                }
                emitter.StopOnPlanetSurfaceHit = !DisableSurfaceHitForWeatherPrecipitation;
                emitter.Loop = true;
                emitter.Play();
            }
            else
            {
                // Let already-spawned particles continue to simulate to planet hit.
                emitter.Stop();
            }
        }

        _lastPrecipState = CurrentState;
    }

    void InvalidatePrecipDirty()
    {
        _lastPrecipState = (PlanetWeatherState)(-1);
    }

    void ApplyPrecipEmitterBudget(
        ParticleEmitter emitter,
        int maxParticles,
        float emissionRate,
        float lifetime,
        SN.Vector3 boxSize,
        bool stretch,
        float stretchLen)
    {
        bool dirty =
            emitter.MaxParticles != maxParticles
            || MathF.Abs(emitter.EmissionRate - emissionRate) > 0.05f
            || MathF.Abs(emitter.Lifetime - lifetime) > 0.01f
            || (emitter.BoxSize - boxSize).LengthSquared() > 0.01f
            || (stretch && (!emitter.StretchAlongVelocity || MathF.Abs(emitter.StretchLength - stretchLen) > 0.01f));

        if (!dirty)
            return;

        emitter.MaxParticles = maxParticles;
        emitter.EmissionRate = emissionRate;
        emitter.Lifetime = lifetime;
        emitter.BoxSize = boxSize;
        if (stretch)
        {
            emitter.StretchAlongVelocity = true;
            emitter.StretchLength = stretchLen;
        }
    }

    static int RainSafeInt(int value) => Math.Max(1, value);

    /// <summary>
    /// True when the eye is under the crust / in a dug tunnel so outdoor precip
    /// should not spawn. Open surface pits with sky above still get snow/rain.
    /// </summary>
    bool IsPrecipitationSheltered(SN.Vector3 worldCamPos)
    {
        if (UnderwaterQuery.AnyPlayerPlanetSubmerged() || UnderwaterQuery.GetState(worldCamPos).HasValue)
            return true;

        if (_terrain == null)
            return false;

        // Dig tunnels / mouths with a roof.
        if (_terrain.ContainsTunnelAir(worldCamPos))
            return true;

        // Deep under the heightfield shell (natural caves, deep chambers).
        if (_terrain.Config != null && _terrain.Config.CameraBelowCrust)
            return true;

        // Immediate under-shell check (latch can lag a frame when entering a mouth).
        if (_terrain.IsUnderShell(worldCamPos, margin: 1.75f))
            return true;

        if (PlanetLifeStreaming.BlocksPrecipitation(worldCamPos))
            return true;

        return false;
    }

    void PollPrecipitationVisibility(float frameDt)
    {
        if (!EnablePrecipitationVisibilityPolling)
        {
            _precipitationVisible = true;
            return;
        }

        _precipVisibilityAccum += frameDt;
        float pollInterval = Math.Max(0.05f, PrecipitationVisibilityPollIntervalSeconds);
        if (_precipVisibilityAccum < pollInterval)
            return;
        _precipVisibilityAccum = 0f;

        var camera = ResolveActiveCamera();
        _precipitationVisible = IsPrecipitationVolumeVisible(camera);
    }

    bool IsPrecipitationVolumeVisible(Camera? camera)
    {
        if (camera == null || !camera.IsActiveAndEnabled || camera.gameObject == null)
            return true;

        var camPos = new SN.Vector3((float)camera.Transform.Position.X, (float)camera.Transform.Position.Y, (float)camera.Transform.Position.Z);
        var up = ResolvePlanetUp(camPos);

        int layerCount = Math.Max(1, PrecipitationLayers);
        float layerStride = Math.Max(4f, PrecipitationLayerSpacing);
        float heightSpan = Math.Max(0f, layerStride * Math.Max(0, layerCount - 1));
        float radius = Math.Max(6f, PrecipitationArea * 0.75f);
        radius = MathF.Sqrt(radius * radius + heightSpan * heightSpan * 0.25f);

        var center = camPos + up * (Math.Max(0f, PrecipitationHeight) + heightSpan * 0.5f);
        var toVolume = center - camPos;
        float distSq = toVolume.LengthSquared();
        float dist = MathF.Sqrt(Math.Max(1e-8f, distSq));

        // Rain/snow follow the camera just above the player. A FOV test treats
        // "straight up the radial" as off-screen and killed rain in under a second.
        if (dist <= Math.Max(PrecipitationHeight, 8f) + radius)
            return true;
        float near = Math.Max(0.01f, camera.Near);
        float far = Math.Max(near + 0.1f, camera.Far);
        if (dist + radius < near || dist - radius > far)
            return false;

        var forward = TransformUtil.ForwardFrom(camera.Transform);
        if (forward.LengthSquared() <= 1e-8f)
            return true;
        var toNorm = toVolume / dist;
        float dot = SN.Vector3.Dot(forward, toNorm);

        if (camera.Projection == Projection.Perspective)
        {
            float halfFov = Math.Clamp(camera.FieldOfView * 0.5f + PrecipitationVisibilityFovPaddingDegrees, 1f, 179f) * MathF.PI / 180f;
            float angularRadius = dist > 1e-3f
                ? MathF.Asin(Math.Clamp(radius / dist, 0f, 1f))
                : MathF.PI * 0.5f;
            float minDot = MathF.Cos(Math.Clamp(halfFov + angularRadius, 0f, MathF.PI));
            return dot >= minDot;
        }

        // Orthographic: if the volume is behind camera, skip precipitation work.
        return dot >= -0.25f;
    }

    void SetPrecipEmittersActive(bool active, bool clearParticles)
    {
        for (int i = 0; i < _precipEmitters.Count; i++)
        {
            var emitter = _precipEmitters[i];
            if (!active)
            {
                emitter.Stop();
                if (clearParticles)
                    emitter.Clear();
                if (emitter.Enabled)
                    emitter.SetEnabledSilent(false);
            }
            else
            {
                if (!emitter.Enabled)
                    emitter.SetEnabledSilent(true);
            }
        }
    }

    float GetStateHoldDuration(PlanetWeatherState state)
    {
        return state switch
        {
            PlanetWeatherState.Rain => Math.Max(MinStateHoldSeconds, RainStateHoldSeconds),
            PlanetWeatherState.Snow => Math.Max(MinStateHoldSeconds, SnowStateHoldSeconds),
            PlanetWeatherState.Storm => Math.Max(MinStateHoldSeconds, RainStateHoldSeconds + 6f),
            _ => Math.Max(4f, MinStateHoldSeconds * 0.5f),
        };
    }

    void ApplyVegetationCoupling(float growthMul, float windBias)
    {
        float windMul = Math.Clamp(windBias, 0.45f, 1.15f);
        float rain = Math.Max(RainIntensity, CurrentState == PlanetWeatherState.Storm ? 1f : 0f);
        // Cover must reach every active vegetation system — a stale _vegetation
        // reference left GPU grass/trees at uSnow=0 while terrain still snowed.
        var systems = PlanetVegetationSystem.ActiveSystems;
        bool any = false;
        for (int i = 0; i < systems.Count; i++)
        {
            var veg = systems[i];
            if (veg == null || !veg.IsActiveAndEnabled) continue;
            veg.ApplyWeather(Wetness, SnowCoverage, windMul, rain, Cloudiness);
            any = true;
            _vegetation = veg;
        }
        if (!any)
        {
            _vegetation ??= gameObject?.Behaviors.OfType<PlanetVegetationSystem>().FirstOrDefault();
            _vegetation?.ApplyWeather(Wetness, SnowCoverage, windMul, rain, Cloudiness);
        }

        PublishRuntimeWeather(growthMul);
    }

    void PublishRuntimeWeather(float growthMul)
    {
        BiomeWeatherRuntime.Wetness = Wetness;
        BiomeWeatherRuntime.SnowCoverage = SnowCoverage;
        BiomeWeatherRuntime.SnowIntensity = SnowIntensity;
        BiomeWeatherRuntime.CloudTint = SN.Vector3.Lerp(new SN.Vector3(1f, 1f, 1f), new SN.Vector3(0.88f, 0.92f, 1f), Cloudiness)
            * Math.Clamp(growthMul, 0.65f, 1.4f);
    }

    void EnsurePrecipEmitter()
    {
        int targetLayers = Math.Max(1, PrecipitationLayers);
        if (_precipEmitters.Count == targetLayers && _precipObjects.Count == targetLayers) return;
        if (_terrain?.gameObject == null) return;

        for (int i = 0; i < _precipObjects.Count; i++)
            _precipObjects[i].RemoveFromParent();
        _precipObjects.Clear();
        _precipEmitters.Clear();

        for (int i = 0; i < targetLayers; i++)
        {
            var obj = new GameObject($"BiomeWeatherPrecipitation_{i}");
            var emitter = obj.AddBehavior<ParticleEmitter>();
            emitter.Preset = ParticlePreset.Rain;
            emitter.PlayOnAwake = false;
            emitter.ApplyPreset(ParticlePreset.Rain);
            emitter.IsWeather = true;
            emitter.UsePlanetGravity = true;
            emitter.AlignEmissionToGravity = true;
            emitter.StopOnPlanetSurfaceHit = true;
            emitter.Stop();
            _terrain.gameObject.AddChild(obj);
            _precipObjects.Add(obj);
            _precipEmitters.Add(emitter);
        }
    }

    SN.Vector3 ResolveCameraPosition()
    {
        if (TryGetCameraLook(out var origin, out _, out _, out _, out _) && origin.LengthSquared() > 1e-6f)
            return origin;

        var cam = ResolveActiveCamera();
        var live = cam != null
            ? new SN.Vector3((float)cam.Transform.Position.X, (float)cam.Transform.Position.Y, (float)cam.Transform.Position.Z)
            : SN.Vector3.Zero;

        if (_terrain == null)
            return live;

        var last = _terrain.LastCameraPosition;
        var center = _terrain.GetWorldCenter();
        float radius = Math.Max(1f, _terrain.Config?.EffectiveWorldRadius ?? 1f);
        // LastCamera can be (0,0,0) before the first LOD tick — that is inside the planet, not the player.
        if ((last - center).LengthSquared() > (radius * 0.45f) * (radius * 0.45f))
            return last;
        return live.LengthSquared() > 1e-6f ? live : last;
    }

    bool TryGetCameraLook(out SN.Vector3 origin, out SN.Vector3 forward, out SN.Vector3 up, out float fovY, out float aspect)
    {
        origin = SN.Vector3.Zero;
        forward = new SN.Vector3(0f, 0f, -1f);
        up = SN.Vector3.UnitY;
        fovY = 60f;
        aspect = 16f / 9f;
        var vp = Game_Engine.Core.Input.Input.ViewportSize;
        if (vp.X > 1f && vp.Y > 1f)
            aspect = Math.Clamp(vp.X / vp.Y, 0.5f, 3.2f);

        var cam = ResolveActiveCamera();
        if (cam == null)
            return false;

        fovY = Math.Clamp(cam.FieldOfView, 20f, 120f);
        if (!cam.TryGetWorldLookRay(out origin, out forward))
            return false;

        if (cam.gameObject != null)
        {
            if (cam.UseLookOverride)
            {
                up = cam.LookUp.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(cam.LookUp) : cam.WorldUp;
            }
            else
            {
                var world = SceneGraphUtil.AccumulateWorld(cam.gameObject);
                up = SN.Vector3.TransformNormal(SN.Vector3.UnitY, world);
            }
        }
        if (up.LengthSquared() < 1e-8f)
            up = cam.WorldUp.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(cam.WorldUp) : SN.Vector3.UnitY;
        else
            up = SN.Vector3.Normalize(up);

        up -= forward * SN.Vector3.Dot(up, forward);
        if (up.LengthSquared() < 1e-8f)
            up = ResolvePlanetUp(origin);
        else
            up = SN.Vector3.Normalize(up);
        return origin.LengthSquared() > 1e-8f;
    }

    void ClearPrecipitationFrustum()
    {
        for (int i = 0; i < _precipEmitters.Count; i++)
            _precipEmitters[i].ClearCameraFrustumSpawn();
    }

    SN.Vector3 ResolvePlanetUp(SN.Vector3 worldPos)
    {
        if (_terrain?.gameObject != null)
        {
            var center = _terrain.GetWorldCenter();
            var radial = worldPos - center;
            if (radial.LengthSquared() > 1e-4f)
                return SN.Vector3.Normalize(radial);
        }

        var cam = ResolveActiveCamera();
        if (cam != null)
        {
            var up = cam.WorldUp;
            if (up.LengthSquared() > 1e-8f)
                return SN.Vector3.Normalize(up);
        }

        return SN.Vector3.UnitY;
    }

    Camera? ResolveActiveCamera()
    {
        if (_cachedCamera != null && _cachedCamera.IsActiveAndEnabled && _cachedCamera.gameObject != null)
            return _cachedCamera;

        _cachedCamera = CameraService.MainOrFirst();
        if (_cachedCamera != null && _cachedCamera.IsActiveAndEnabled && _cachedCamera.gameObject != null)
            return _cachedCamera;

        _cachedCamera = CameraService.All.FirstOrDefault(c => c.IsActiveAndEnabled && c.gameObject != null);
        return _cachedCamera;
    }

    static float Damp(float current, float target, float speed, float dt)
        => current + (target - current) * (1f - MathF.Exp(-Math.Max(0f, speed) * Math.Max(0f, dt)));

    static SN.Vector3 NormalizeOrFallback(SN.Vector3 v, SN.Vector3 fallback)
    {
        float lsq = v.LengthSquared();
        return lsq > 1e-10f ? v / MathF.Sqrt(lsq) : fallback;
    }

    static float Noise01(int seed, float x)
    {
        int n = (int)(x * 1024f) ^ seed;
        unchecked
        {
            uint u = (uint)n;
            u ^= u << 13;
            u ^= u >> 17;
            u ^= u << 5;
            return (u & 0x00FFFFFF) / 16777215f;
        }
    }

    void ValidateBoundaryTransition()
    {
        if (!EnableDiagnostics) return;
        if (string.IsNullOrEmpty(_lastDominantBiomeName))
        {
            _lastDominantBiomeName = DominantBiomeName;
            _lastDominantBiomeWeight = DominantBiomeWeight;
            return;
        }

        float delta = MathF.Abs(DominantBiomeWeight - _lastDominantBiomeWeight);
        if (DominantBiomeName != _lastDominantBiomeName && delta > Math.Max(0.1f, BoundaryTransitionWarnDelta))
        {
            Log.Warning($"[PlanetWeatherController] sharp biome transition {_lastDominantBiomeName}->{DominantBiomeName} delta={delta:F2}");
        }

        _lastDominantBiomeName = DominantBiomeName;
        _lastDominantBiomeWeight = DominantBiomeWeight;
    }

    void CaptureBaselines()
    {
        _atmo ??= gameObject?.Behaviors.OfType<PlanetAtmosphere>().FirstOrDefault();
        if (_atmo != null && !_capturedAtmosphere)
        {
            _baseAtmoAmbient = _atmo.Ambient;
            _baseAtmoSunIntensity = _atmo.SunIntensity;
            _baseAtmoEnableClouds = _atmo.EnableClouds;
            _baseAtmoCloudCoverage = _atmo.CloudCoverage;
            _baseAtmoCloudDensity = _atmo.CloudDensity;
            _baseAtmoCloudSpeed = _atmo.CloudSpeed;
            _capturedAtmosphere = true;
        }

        _post ??= PostProcessVolume.GetActive();
        if (_post != null && !_capturedPost)
        {
            _basePostFogEnabled = _post.FogEnabled;
            _basePostFogColor = _post.FogColor;
            _basePostFogDensity = _post.FogDensity;
            _basePostFogStart = _post.FogStart;
            _basePostFogEnd = _post.FogEnd;
            _basePostVolFogEnabled = _post.VolumetricFogEnabled;
            _basePostVolFogDensity = _post.VolumetricFogDensity;
            _basePostVolFogMaxDistance = _post.VolumetricFogMaxDistance;
            _capturedPost = true;
        }

        if (!_capturedWind)
        {
            _baseWindAmplitude = WindSystem.Amplitude;
            _baseWindGustiness = WindSystem.Gustiness;
            _baseWindTurbulenceFrequency = WindSystem.TurbulenceFrequency;
            _capturedWind = true;
        }
    }

    void RestoreBaselines()
    {
        if (_capturedAtmosphere && _atmo != null)
        {
            _atmo.Ambient = _baseAtmoAmbient;
            _atmo.SunIntensity = _baseAtmoSunIntensity;
            _atmo.EnableClouds = _baseAtmoEnableClouds;
            _atmo.CloudCoverage = _baseAtmoCloudCoverage;
            _atmo.CloudDensity = _baseAtmoCloudDensity;
            _atmo.CloudSpeed = _baseAtmoCloudSpeed;
        }

        if (_capturedPost && _post != null)
        {
            _post.FogEnabled = _basePostFogEnabled;
            _post.FogColor = _basePostFogColor;
            _post.FogDensity = _basePostFogDensity;
            _post.FogStart = _basePostFogStart;
            _post.FogEnd = _basePostFogEnd;
            _post.VolumetricFogEnabled = _basePostVolFogEnabled;
            _post.VolumetricFogDensity = _basePostVolFogDensity;
            _post.VolumetricFogMaxDistance = _basePostVolFogMaxDistance;
        }

        if (_capturedWind)
        {
            WindSystem.Amplitude = _baseWindAmplitude;
            WindSystem.Gustiness = _baseWindGustiness;
            WindSystem.TurbulenceFrequency = _baseWindTurbulenceFrequency;
        }

        for (int i = 0; i < _precipEmitters.Count; i++)
        {
            _precipEmitters[i].Stop();
            _precipEmitters[i].Clear();
            if (_precipEmitters[i].Enabled)
                _precipEmitters[i].SetEnabledSilent(false);
        }

        BiomeWeatherRuntime.Wetness = 0f;
        BiomeWeatherRuntime.SnowCoverage = 0f;
        BiomeWeatherRuntime.SnowIntensity = 0f;
        BiomeWeatherRuntime.CloudTint = new SN.Vector3(1f, 1f, 1f);
        _effectsApplied = false;
    }
}
