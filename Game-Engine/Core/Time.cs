using System;

namespace Game_Engine.Core
{
    /// Global frame timing for scripts.
    public static class Time
    {
        public const float DefaultFixedDeltaTime = 1f / 60f;
        public const float DefaultMaximumDeltaTime = 0.1f;
        public const int DefaultMaximumFixedStepsPerFrame = 5;

        // Accumulated clocks
        public static float time { get; private set; }              // scaled seconds since Play (Update clock)
        public static float unscaledTime { get; private set; }      // wall-clock seconds since Play
        public static float fixedTime { get; private set; }         // scaled seconds since Play (Fixed clock)
        public static float unscaledFixedTime { get; private set; }

        // Per-step deltas
        public static float deltaTime { get; private set; }         // last Update dt after timeScale / pause
        public static float unscaledDeltaTime { get; private set; } // last Update dt, ignoring timeScale
        public static float unscaledFixedDeltaTime { get; private set; }

        static float _projectFixedStep = DefaultFixedDeltaTime;
        static float _fixedStep = DefaultFixedDeltaTime;
        static float _fixedDeltaTime = DefaultFixedDeltaTime;

        /// <summary>
        /// Length of one physics / FixedUpdate step in game seconds. Inside FixedUpdate this is the current step;
        /// setting it changes the step used from the next frame on (the project default comes from physics settings).
        /// <see cref="timeScale"/> changes how often steps run, not their length.
        /// </summary>
        public static float fixedDeltaTime
        {
            get => _fixedDeltaTime;
            set
            {
                if (!(value > 0f) || float.IsInfinity(value)) return;
                _fixedStep = Math.Clamp(value, 0.0001f, 1f);
                _fixedDeltaTime = _fixedStep;
            }
        }

        static float _maximumDeltaTime = DefaultMaximumDeltaTime;

        /// <summary>Longest frame time (seconds) fed to Update and the fixed-step accumulator; longer frames slow the game down instead of spiralling.</summary>
        public static float maximumDeltaTime
        {
            get => _maximumDeltaTime;
            set { if (value > 0f && !float.IsInfinity(value)) _maximumDeltaTime = Math.Clamp(value, 0.001f, 10f); }
        }

        static int _maxFixedSteps = DefaultMaximumFixedStepsPerFrame;

        /// <summary>Upper bound on fixed steps run in one frame; leftover time beyond it is dropped.</summary>
        public static int maximumFixedStepsPerFrame
        {
            get => _maxFixedSteps;
            set => _maxFixedSteps = Math.Clamp(value, 1, 100);
        }

        /// <summary>
        /// How far (0..1) the current frame lies between the last fixed step and the next one.
        /// Interpolated rigidbodies render at <c>lerp(previous, current, factor)</c>.
        /// </summary>
        public static float fixedInterpolationFactor { get; internal set; }

        /// <summary>True while FixedUpdate / physics callbacks run.</summary>
        public static bool inFixedTimeStep { get; private set; }

        // Counters
        public static int frameCount { get; private set; }
        public static int fixedFrameCount { get; private set; }

        static float _timeScale = 1f;

        /// <summary>Scale applied to <see cref="deltaTime"/> and to the time accumulated for fixed steps. Clamped to ≥ 0.</summary>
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

        /// <summary>Project physics settings: default step and frame-time limits restored by every Play start.</summary>
        internal static void ConfigureProjectDefaults(float fixedStep, float maxDelta, int maxSteps)
        {
            _projectFixedStep = fixedStep > 0f && !float.IsInfinity(fixedStep) ? Math.Clamp(fixedStep, 0.0001f, 1f) : DefaultFixedDeltaTime;
            maximumDeltaTime = maxDelta;
            maximumFixedStepsPerFrame = maxSteps;
            _fixedStep = _fixedDeltaTime = _projectFixedStep;
        }

        internal static float ProjectFixedDeltaTime => _projectFixedStep;

        /// <summary>The configured step (what the next fixed step will use).</summary>
        internal static float FixedStep => _fixedStep;

        internal static void Reset()
        {
            time = unscaledTime = fixedTime = unscaledFixedTime = 0f;
            deltaTime = unscaledDeltaTime = unscaledFixedDeltaTime = 0f;
            _fixedStep = _fixedDeltaTime = _projectFixedStep;
            fixedInterpolationFactor = 0f;
            inFixedTimeStep = false;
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

        /// <summary>Start one fixed step of <paramref name="dt"/> game seconds (0 while frozen).</summary>
        internal static void BeginFixedUpdate(double dt)
        {
            float step = (float)Math.Max(0.0, dt);
            _fixedDeltaTime = IsFrozen ? 0f : step;
            unscaledFixedDeltaTime = _timeScale > 0f && !IsFrozen ? step / _timeScale : step;
            unscaledFixedTime += unscaledFixedDeltaTime;
            fixedTime += _fixedDeltaTime;
            fixedFrameCount++;
        }

        internal static void SetInFixedStep(bool value)
        {
            inFixedTimeStep = value;
            if (!value) _fixedDeltaTime = _fixedStep;
        }
    }
}
