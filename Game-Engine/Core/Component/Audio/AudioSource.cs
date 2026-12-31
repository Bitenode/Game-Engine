#nullable enable
using System;
using Game_Engine.Core.Audio;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Audio source component — plays sound clips with 3D spatial audio support.
    /// Attach to any GameObject; distance attenuation, stereo pan and Doppler are calculated from the
    /// AudioListener's position each frame.
    /// Clips decode in the background (Play before the clip is ready starts it as soon as it is), and long clips stream.
    /// </summary>
    [ComponentCategory("Audio")]
    public sealed class AudioSource : Behavior
    {
        // ── Clip ──
        [Persist]
        [AssetPath(AssetPathKind.Audio)]
        public string ClipPath { get; set; } = "";

        /// <summary>Auto streams large files (music) and fully decodes small ones.</summary>
        [Persist] public AudioClipLoadMode LoadMode { get; set; } = AudioClipLoadMode.Auto;

        // ── Playback ──
        [Persist, Range(0f, 2f)] public float Volume { get; set; } = 1f;
        [Persist, Range(0.1f, 3f)] public float Pitch { get; set; } = 1f;
        [Persist] public bool Loop { get; set; } = false;
        [Persist] public bool PlayOnAwake { get; set; } = true;
        [Persist] public bool Mute { get; set; } = false;

        /// <summary>Keep playing while the game is paused (Time.paused, timeScale 0 or the editor Pause button). Use for UI and pause-menu music.</summary>
        [Persist] public bool IgnorePause { get; set; } = false;

        // ── Spatial ──
        [Persist, Range(0f, 1f)] public float SpatialBlend { get; set; } = 1f;    // 0 = 2D, 1 = full 3D
        [Persist] public AudioRolloffMode RolloffMode { get; set; } = AudioRolloffMode.Linear;
        [Persist] public float MinDistance { get; set; } = 1f;
        [Persist] public float MaxDistance { get; set; } = 50f;

        /// <summary>
        /// Keys for <see cref="AudioRolloffMode.Custom"/>: <c>distance:volume</c> pairs, distance as a fraction of MaxDistance (0..1).
        /// </summary>
        [Persist] public string CustomRolloffCurve { get; set; } = AudioRolloffCurve.DefaultText;

        /// <summary>Stereo spread in degrees: 0 = point source (full panning), 180 = centered, 360 = mirrored.</summary>
        [Persist, Range(0f, 360f)] public float Spread { get; set; } = 0f;

        /// <summary>Doppler pitch shift strength (0 = off, 1 = physical). The shift is limited to one octave.</summary>
        [Persist, Range(0f, 5f)] public float DopplerLevel { get; set; } = 0f;

        // ── Channel & Mixer Group ──
        [Persist] public AudioChannel Channel { get; set; } = AudioChannel.SFX;

        /// <summary>
        /// Optional <see cref="Game_Engine.Core.Audio.AudioMixer"/> group name (e.g. "SFX", "Music", "Footsteps", "Weapons", "Ambient", "UI", "Voice").
        /// When empty, defaults to the group matching <see cref="Channel"/>.
        /// </summary>
        [Persist] public string MixerGroup { get; set; } = "";

        // ── Runtime state ──
        private AudioHandle? _handle;
        private bool _userPaused;
        private bool _gamePaused;

        private SN.Vector3 _lastPosition;
        internal void ShiftCachedWorld(SN.Vector3 delta) => _lastPosition += delta;
        private bool _hasLastPosition;
        private SN.Vector3 _velocity;
        private float _dopplerPitch = 1f;

        private string? _mixerCacheKey;
        private AudioChannel _mixerCacheChannel;
        private int _mixerCacheVersion = int.MinValue;
        private AudioMixerGroup? _mixerCacheMaster;
        private AudioMixerGroup? _cachedMixerGroup;
        private int _mixerLookupCount;

        private string? _curveText;
        private AudioRolloffCurve? _curve;

        /// <summary>True if currently playing audio (or waiting for its clip to finish loading).</summary>
        public bool IsPlaying => _handle != null && _handle.IsPlaying;

        /// <summary>True while paused by <see cref="Pause"/> or by the game pause.</summary>
        public bool IsPaused => _handle != null && _handle.IsPaused;

        /// <summary>True while the clip is still decoding / the stream is opening.</summary>
        public bool IsLoading => _handle != null && _handle.IsLoading;

        /// <summary>World-space velocity estimated from frame-to-frame movement (used for Doppler).</summary>
        public SN.Vector3 Velocity => _velocity;

        /// <summary>Pitch multiplier currently applied by Doppler (1 = none).</summary>
        public float CurrentDopplerPitch => _dopplerPitch;

        internal int MixerLookupCount => _mixerLookupCount;

        public override void Awake()
        {
            AudioManager.Register(this);
            if (!string.IsNullOrWhiteSpace(ClipPath))
                AudioBackend.Preload(ClipPath, LoadMode);
        }

        public override void Start()
        {
            // Only auto-play if the component is actually enabled
            if (Enabled && PlayOnAwake && !string.IsNullOrEmpty(ClipPath))
                Play();
        }

        public override void Update()
        {
            // Safety: if we're disabled but audio is still playing, stop it
            if (!Enabled)
            {
                if (_handle != null) Stop();
                return;
            }

            SetGamePaused(AudioManager.ShouldPauseGameplay);

            if (_handle == null || !_handle.IsPlaying)
            {
                _hasLastPosition = false;
                return;
            }

            var position = GetWorldPosition();
            TrackVelocity(position, Time.deltaTime);
            ComputeMix(position, out float vol, out float pan, out float doppler);
            _dopplerPitch = doppler;
            _handle.Volume = Mute ? 0f : vol;
            _handle.Pan = pan;
            _handle.Pitch = Pitch * doppler;
            _handle.Loop = Loop;
        }

        public override void OnEnable()
        {
            base.OnEnable();
        }

        public override void OnDisable()
        {
            // Stop audio when component is disabled
            Stop();
            base.OnDisable();
        }

        public override void OnDestroy()
        {
            Stop();
            AudioManager.Unregister(this);
        }

        /// <summary>Start playing the assigned clip. If it is still decoding, playback starts as soon as it is ready.</summary>
        public void Play()
        {
            // Stop any existing playback first
            Stop();

            if (string.IsNullOrWhiteSpace(ClipPath)) return;

            var position = GetWorldPosition();
            _lastPosition = position;
            _hasLastPosition = true;
            ComputeMix(position, out float vol, out float pan, out float doppler);
            _dopplerPitch = doppler;
            _handle = AudioBackend.Play(ClipPath, Mute ? 0f : vol, Pitch * doppler, Loop, ResolveMixerGroupName(), LoadMode);

            if (_handle != null)
            {
                _handle.Pan = pan;
                _gamePaused = AudioManager.ShouldPauseGameplay && !IgnorePause;
                if (_gamePaused) _handle.Pause();
                Log.Info($"[AudioSource] Playing: {ClipPath}");
            }
        }

        /// <summary>Stop playback and release resources.</summary>
        public void Stop()
        {
            if (_handle != null)
            {
                _handle.Stop();
                _handle = null;
            }
            _userPaused = false;
            _gamePaused = false;
        }

        /// <summary>Pause playback without releasing resources.</summary>
        public void Pause()
        {
            _userPaused = true;
            _handle?.Pause();
        }

        /// <summary>Resume from paused position (stays paused while the game is paused unless <see cref="IgnorePause"/>).</summary>
        public void UnPause()
        {
            _userPaused = false;
            if (!_gamePaused) _handle?.Resume();
        }

        /// <summary>Apply the game-wide pause. Sources with <see cref="IgnorePause"/> are unaffected.</summary>
        internal void SetGamePaused(bool paused)
        {
            bool want = paused && !IgnorePause;
            if (want == _gamePaused) return;
            _gamePaused = want;
            if (_handle == null) return;
            if (want) _handle.Pause();
            else if (!_userPaused) _handle.Resume();
        }

        /// <summary>Resolve the target AudioMixer group name for this source.</summary>
        public string ResolveMixerGroupName()
        {
            if (!string.IsNullOrWhiteSpace(MixerGroup))
                return MixerGroup.Trim();

            return Channel switch
            {
                AudioChannel.Music => "Music",
                AudioChannel.Master => "Master",
                _ => "SFX"
            };
        }

        /// <summary>Mixer group for this source, cached until <see cref="MixerGroup"/>, <see cref="Channel"/> or the mixer hierarchy changes.</summary>
        public AudioMixerGroup? ResolveMixerGroup()
        {
            var master = AudioMixer.Master;
            int version = AudioMixer.StructureVersion;
            var key = MixerGroup;
            if (version == _mixerCacheVersion
                && ReferenceEquals(master, _mixerCacheMaster)
                && Channel == _mixerCacheChannel
                && string.Equals(key, _mixerCacheKey, StringComparison.Ordinal))
                return _cachedMixerGroup;

            _cachedMixerGroup = AudioMixer.FindGroup(ResolveMixerGroupName());
            _mixerLookupCount++;
            _mixerCacheVersion = version;
            _mixerCacheMaster = master;
            _mixerCacheChannel = Channel;
            _mixerCacheKey = key;
            return _cachedMixerGroup;
        }

        /// <summary>World position of this source.</summary>
        public SN.Vector3 GetWorldPosition() => Transform.WorldPosition;

        internal void TrackVelocity(SN.Vector3 position, float dt)
        {
            if (!_hasLastPosition)
            {
                _lastPosition = position;
                _hasLastPosition = true;
                _velocity = SN.Vector3.Zero;
                return;
            }
            if (dt <= 1e-5f) return;

            var raw = (position - _lastPosition) / dt;
            _lastPosition = position;
            // Teleports and respawns would otherwise produce a huge one-frame Doppler spike.
            if (!float.IsFinite(raw.LengthSquared()) || raw.LengthSquared() > TeleportSpeed * TeleportSpeed)
                raw = SN.Vector3.Zero;
            _velocity = SN.Vector3.Lerp(_velocity, raw, VelocitySmoothing);
        }

        const float TeleportSpeed = 500f;
        const float VelocitySmoothing = 0.5f;

        AudioRolloffCurve GetRolloffCurve()
        {
            if (_curve == null || !ReferenceEquals(_curveText, CustomRolloffCurve))
            {
                _curveText = CustomRolloffCurve;
                _curve = AudioRolloffCurve.Parse(_curveText);
            }
            return _curve;
        }

        float BaseVolume()
        {
            float channelVol = Channel == AudioChannel.Music
                ? AudioManager.MusicVolume
                : AudioManager.SFXVolume;

            float vol = Volume * AudioManager.MasterVolume * channelVol;
            var mix = ResolveMixerGroup();
            if (mix != null) vol *= mix.EffectiveVolume;
            return vol;
        }

        /// <summary>Volume (with distance attenuation, occlusion and channel volumes), stereo pan and Doppler pitch multiplier.</summary>
        void ComputeMix(SN.Vector3 sourcePos, out float volume, out float pan, out float dopplerPitch)
        {
            float vol = BaseVolume();
            pan = 0f;
            dopplerPitch = 1f;

            var listener = AudioManager.Listener;
            if (SpatialBlend > 0f && listener != null)
            {
                var listenerPos = listener.GetWorldPosition();
                float dist = SN.Vector3.Distance(sourcePos, listenerPos);
                float blend = Math.Clamp(SpatialBlend, 0f, 1f);
                float atten = AudioSpatial.Rolloff(RolloffMode, dist, MinDistance, MaxDistance,
                    RolloffMode == AudioRolloffMode.Custom ? GetRolloffCurve() : null);

                vol *= (1f - blend) + blend * atten;
                vol *= AudioOcclusion.ComputeOcclusion(listenerPos, sourcePos);
                pan = AudioSpatial.Pan(sourcePos, listenerPos, listener.GetWorldRight(), blend, Spread);
                if (DopplerLevel > 0.001f)
                    dopplerPitch = AudioSpatial.DopplerPitch(sourcePos, _velocity, listenerPos, listener.Velocity, DopplerLevel * blend);
            }

            volume = Math.Clamp(vol, 0f, 2f);
        }
    }

    /// <summary>Audio channel for volume control separation.</summary>
    public enum AudioChannel { Master, Music, SFX }
}
