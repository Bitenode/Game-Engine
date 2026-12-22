#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core
{
    /// <summary>
    /// Central audio manager — tracks all AudioSources and the active AudioListener.
    /// Manages volume channels, spatial audio processing, playback state and the game pause.
    /// </summary>
    public static class AudioManager
    {
        // ── Volume channels ──
        public static float MasterVolume { get; set; } = 1f;
        public static float MusicVolume { get; set; } = 0.8f;
        public static float SFXVolume { get; set; } = 1f;

        // ── Registry ──
        private static readonly List<AudioSource> _sources = new(64);
        private static AudioListener? _listener;

        /// <summary>Active audio listener (the "ears").</summary>
        public static AudioListener? Listener => _listener;

        /// <summary>All registered audio sources.</summary>
        public static IReadOnlyList<AudioSource> Sources => _sources;

        // ── Pause ──
        private static bool _hostPaused;

        /// <summary>
        /// True while gameplay audio is paused: <see cref="Time.paused"/>, <see cref="Time.timeScale"/> 0, or the host
        /// (editor Pause button) paused the game. Updated once per frame by <see cref="UpdateListenerTransform"/>.
        /// AudioSources with <see cref="AudioSource.IgnorePause"/> keep playing.
        /// </summary>
        public static bool IsGameplayPaused { get; private set; }

        /// <summary>Live pause condition (not yet applied to sources if it changed this frame).</summary>
        public static bool ShouldPauseGameplay => _hostPaused || Time.IsFrozen;

        /// <summary>Set by the game host when it suspends the whole game loop (e.g. the editor's Pause button).</summary>
        public static void SetHostPaused(bool paused)
        {
            _hostPaused = paused;
            UpdatePauseState();
        }

        /// <summary>Pause or resume gameplay sources if the pause condition changed.</summary>
        public static void UpdatePauseState()
        {
            bool paused = ShouldPauseGameplay;
            if (paused == IsGameplayPaused) return;
            IsGameplayPaused = paused;
            for (int i = 0; i < _sources.Count; i++)
                _sources[i].SetGamePaused(paused);
        }

        internal static void Register(AudioSource src)
        {
            if (src != null && !_sources.Contains(src))
                _sources.Add(src);
        }

        internal static void Unregister(AudioSource src)
        {
            if (src != null) _sources.Remove(src);
        }

        internal static void SetListener(AudioListener listener)
        {
            _listener = listener;
            // Initialize audio backend when a listener is first set
            AudioBackend.EnsureInit();
        }

        internal static void ClearListener(AudioListener listener)
        {
            if (ReferenceEquals(_listener, listener))
                _listener = null;
        }

        /// <summary>Play a one-shot sound at a world position (fire-and-forget).</summary>
        public static void PlayOneShot(string clipPath, SN.Vector3 position, float volume = 1f, string? mixerGroup = null)
        {
            float spatial = 1f;
            var listener = _listener;
            if (listener != null)
            {
                var lp = listener.GetWorldPosition();
                float dist = SN.Vector3.Distance(lp, position);
                spatial = Math.Clamp(1f - dist / 50f, 0.05f, 1f);
                spatial *= Game_Engine.Core.Audio.AudioOcclusion.ComputeOcclusion(lp, position);
            }
            AudioBackend.PlayOneShot(clipPath, volume * spatial, mixerGroup ?? "SFX");
        }

        /// <summary>Stop all playing audio sources.</summary>
        public static void StopAll()
        {
            for (int i = 0; i < _sources.Count; i++)
                _sources[i].Stop();
        }

        /// <summary>Pause all playing audio sources (including those with IgnorePause).</summary>
        public static void PauseAll()
        {
            for (int i = 0; i < _sources.Count; i++)
            {
                if (_sources[i].IsPlaying)
                    _sources[i].Pause();
            }
        }

        /// <summary>Resume all paused audio sources.</summary>
        public static void ResumeAll()
        {
            for (int i = 0; i < _sources.Count; i++)
                _sources[i].UnPause();
        }

        /// <summary>
        /// Per-frame audio update: applies the game pause to sources and pushes the listener transform to the backend.
        /// </summary>
        public static void UpdateListenerTransform()
        {
            UpdatePauseState();
            if (_listener == null || _listener.gameObject == null) return;
            AudioBackend.SetListenerPosition(_listener.GetWorldPosition(), _listener.GetWorldForward(), _listener.Transform.Up);
        }

        /// <summary>Shut down the audio system. Call on application exit.</summary>
        public static void Shutdown()
        {
            StopAll();
            AudioBackend.Shutdown();
        }
    }
}
