#nullable enable
using System;
using Game_Engine.Core.Biome.Graph;
using Game_Engine.Core.Planet;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

/// <summary>
/// Lightweight companion attached by <see cref="PlanetTerrain"/> when compiled
/// <see cref="AmbientSoundscapeRecipe"/> nodes exist. Polls local biome, time-of-day,
/// and underwater state every 0.25s and smoothly crossfades looping <see cref="AudioSource"/> clips.
/// </summary>
[ComponentCategory("Environment")]
public sealed class PlanetAmbientAudio : Behavior
{
    const float PollIntervalSec = 0.25f;

    AmbientSoundscapeRecipe[] _soundscapes = Array.Empty<AmbientSoundscapeRecipe>();
    AudioSource? _sourceA;
    AudioSource? _sourceB;
    bool _activeIsA = true;
    string _currentClip = "";
    float _targetVolume = 0.5f;
    float _crossfadeDuration = 2.5f;
    float _crossfadeT = 1f;
    float _pollTimer;

    public AmbientSoundscapeRecipe[] Soundscapes => _soundscapes;

    public override void OnEnable()
    {
        base.OnEnable();
        if (gameObject == null) return;
        var behaviors = gameObject.Behaviors;
        for (int i = 0; i < behaviors.Count; i++)
        {
            if (behaviors[i] is not PlanetAmbientAudio existing) continue;
            if (ReferenceEquals(existing, this)) return;
            gameObject.RemoveBehavior(this);
            return;
        }
    }

    public override void OnDisable()
    {
        StopSources();
        base.OnDisable();
    }

    public override void OnDestroy()
    {
        StopSources();
        base.OnDestroy();
    }

    public void ApplyRecipes(AmbientSoundscapeRecipe[]? recipes)
    {
        _soundscapes = recipes ?? Array.Empty<AmbientSoundscapeRecipe>();
        if (_soundscapes.Length == 0)
        {
            StopSources();
            _currentClip = "";
        }
    }

    public override void Update()
    {
        if (gameObject == null || _soundscapes.Length == 0)
            return;

        float dt = MathF.Min(0.1f, Time.deltaTime);

        // Advance active crossfade every frame
        if (_crossfadeT < 1f)
        {
            float dur = MathF.Max(0.1f, _crossfadeDuration);
            _crossfadeT = MathF.Min(1f, _crossfadeT + dt / dur);
            var incoming = _activeIsA ? _sourceA : _sourceB;
            var outgoing = _activeIsA ? _sourceB : _sourceA;
            if (incoming != null)
                incoming.Volume = _targetVolume * _crossfadeT;
            if (outgoing != null)
            {
                outgoing.Volume = _targetVolume * (1f - _crossfadeT);
                if (_crossfadeT >= 1f && outgoing.IsPlaying)
                    outgoing.Stop();
            }
        }

        _pollTimer -= dt;
        if (_pollTimer > 0f) return;
        _pollTimer = PollIntervalSec;

        var terrain = GetComponent<PlanetTerrain>();
        if (terrain?.Config == null) return;

        var worldCenter = SceneGraphUtil.AccumulateWorld(gameObject).Translation;
        var camPos = terrain.LastCameraPosition;
        var camVec = camPos - worldCenter;
        float camDist = camVec.Length();
        if (camDist < 1f) return;
        var camDir = camVec / camDist;

        // Determine underwater state
        var water = terrain.SampleWaterSurface(camDir);
        float worldScale = MathF.Max(0.0001f, terrain.Config.WorldRadiusScale);
        bool underwater = water.Mask > 0.15f
            && water.Kind != PlanetWaterKind.Lava
            && camDist < water.Radius * worldScale;

        // Determine day vs night from PlanetAtmosphere sun direction (fallback: daytime)
        bool isNight = false;
        var atmo = terrain.Atmosphere ?? GetComponent<PlanetAtmosphere>();
        if (atmo != null)
        {
            var sunDir = atmo.SunDirectionOverride;
            if (sunDir.LengthSquared() > 1e-4f)
                isNight = SN.Vector3.Dot(camDir, SN.Vector3.Normalize(sunDir)) < -0.05f;
        }

        // Dominant biome at camera column
        string biomeName = "";
        if (terrain.BiomeMap != null)
        {
            var blends = terrain.BiomeMap.GetBiomes(camDir);
            if (blends.Length > 0)
                biomeName = blends[0].Biome.Name;
        }

        var match = FindBestRecipe(biomeName, camDir, terrain.Config);
        if (match == null) return;

        string desiredClip = SelectClip(match, underwater, isNight);
        if (string.IsNullOrWhiteSpace(desiredClip))
            return;

        if (!string.Equals(desiredClip, _currentClip, StringComparison.OrdinalIgnoreCase))
            CrossfadeTo(desiredClip, Math.Clamp(match.Volume, 0f, 1.5f), MathF.Max(0.1f, match.CrossfadeSeconds));
    }

    AmbientSoundscapeRecipe? FindBestRecipe(string biomeName, SN.Vector3 dir, PlanetConfig config)
    {
        AmbientSoundscapeRecipe? fallback = null;
        for (int i = 0; i < _soundscapes.Length; i++)
        {
            var s = _soundscapes[i];
            if (PlanetSurfaceUtility.SampleNodeMask(config, s.NodeId, dir, 0.5f) <= 0.1f)
                continue;
            if (string.IsNullOrWhiteSpace(s.TargetBiome))
            {
                fallback ??= s;
                continue;
            }
            if (string.Equals(s.TargetBiome, biomeName, StringComparison.OrdinalIgnoreCase))
                return s;
        }
        return fallback ?? (_soundscapes.Length > 0 ? _soundscapes[0] : null);
    }

    static string SelectClip(AmbientSoundscapeRecipe r, bool underwater, bool isNight)
    {
        if (underwater && !string.IsNullOrWhiteSpace(r.UnderwaterClipPath))
            return r.UnderwaterClipPath;
        if (isNight && !string.IsNullOrWhiteSpace(r.NightClipPath))
            return r.NightClipPath;
        if (!string.IsNullOrWhiteSpace(r.DayClipPath))
            return r.DayClipPath;
        if (!string.IsNullOrWhiteSpace(r.NightClipPath))
            return r.NightClipPath;
        return r.UnderwaterClipPath ?? "";
    }

    void EnsureSources()
    {
        if (gameObject == null) return;
        if (_sourceA == null)
        {
            _sourceA = new AudioSource
            {
                Loop = true,
                PlayOnAwake = false,
                SpatialBlend = 0f,
                Channel = AudioChannel.Music,
                MixerGroup = "Ambient",
                Volume = 0f
            };
            gameObject.AddBehavior(_sourceA);
        }
        if (_sourceB == null)
        {
            _sourceB = new AudioSource
            {
                Loop = true,
                PlayOnAwake = false,
                SpatialBlend = 0f,
                Channel = AudioChannel.Music,
                MixerGroup = "Ambient",
                Volume = 0f
            };
            gameObject.AddBehavior(_sourceB);
        }
    }

    void CrossfadeTo(string clipPath, float volume, float fadeSec)
    {
        EnsureSources();
        _activeIsA = !_activeIsA;
        var incoming = _activeIsA ? _sourceA : _sourceB;
        if (incoming == null) return;

        _currentClip = clipPath;
        _targetVolume = volume;
        _crossfadeDuration = fadeSec;
        _crossfadeT = 0f;

        incoming.Stop();
        incoming.ClipPath = clipPath;
        incoming.Volume = 0f;
        incoming.Loop = true;
        incoming.Play();
    }

    void StopSources()
    {
        _sourceA?.Stop();
        _sourceB?.Stop();
    }
}
