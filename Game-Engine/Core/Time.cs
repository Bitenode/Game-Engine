using System;

namespace Game_Engine.Core
{
    /// Global frame timing for scripts.
    public static class Time
    {
        // Accumulated clocks
        public static float time { get; private set; }              // scaled seconds since Play (Update clock)
        public static float unscaledTime { get; private set; }      // wall-clock seconds since Play
        public static float fixedTime { get; private set; }         // scaled seconds since Play (Fixed clock)
        public static float unscaledFixedTime { get; private set; }

        // Per-step deltas
        public static float deltaTime { get; private set; }         // last Update dt after timeScale / pause
        public static float unscaledDeltaTime { get; private set; } // last Update dt, ignoring timeScale
        public static float fixedDeltaTime { get; private set; }
        public static float unscaledFixedDeltaTime { get; private set; }

        // Counters
        public static int frameCount { get; private set; }
        public static int fixedFrameCount { get; private set; }

        static float _timeScale = 1f;

        /// <summary>Scale applied to <see cref="deltaTime"/> and <see cref="fixedDeltaTime"/>. Clamped to ≥ 0.</summary>
        public static float timeScale
        {
            get => _timeScale;
            set => _timeScale = value < 0f ? 0f : value;
        }

        /// <summary>
        /// When true, scaled clocks freeze (<see cref="deltaTime"/> is 0). Unscaled clocks still advance.
        /// FixedUpdate / physics steps are skipped while paused or when <see cref="timeScale"/> is 0.
        /// </summary>
        public static bool paused { get; set; }

        /// <summary>True when gameplay clocks should not advance (pause or zero timeScale).</summary>
        public static bool IsFrozen => paused || _timeScale <= 0f;

        internal static void Reset()
        {
            time = unscaledTime = fixedTime = unscaledFixedTime = 0f;
            deltaTime = unscaledDeltaTime = fixedDeltaTime = unscaledFixedDeltaTime = 0f;
            frameCount = fixedFrameCount = 0;
            _timeScale = 1f;
            paused = false;
        }

        internal static void BeginUpdate(double dt)
        {
            unscaledDeltaTime = (float)Math.Max(0.0, dt);
            unscaledTime += unscaledDeltaTime;
            float scale = IsFrozen ? 0f : _timeScale;
            deltaTime = unscaledDeltaTime * scale;
            time += deltaTime;
            frameCount++;
        }

        internal static void BeginFixedUpdate(double dt)
        {
            unscaledFixedDeltaTime = (float)Math.Max(0.0, dt);
            unscaledFixedTime += unscaledFixedDeltaTime;
            float scale = IsFrozen ? 0f : _timeScale;
            fixedDeltaTime = unscaledFixedDeltaTime * scale;
            fixedTime += fixedDeltaTime;
            fixedFrameCount++;
        }
    }
}
