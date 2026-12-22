#nullable enable
using System;
using Game_Engine.Core.Component;
using Game_Engine.Core.Physics;

namespace Game_Engine.Core
{
    /// <summary>
    /// Fixed-timestep accumulator shared by editor Play and the standalone player. Called once per rendered frame:
    /// scaled frame time is accumulated and whole <see cref="Time.fixedDeltaTime"/> steps are run
    /// (at most <see cref="Time.maximumFixedStepsPerFrame"/>), then <see cref="Time.fixedInterpolationFactor"/> is updated.
    /// </summary>
    public sealed class FixedStepper
    {
        double _accum;

        /// <summary>Scaled seconds waiting for the next step.</summary>
        public double Accumulator => _accum;

        /// <summary>Optional wrapper around each step (editor profiler scopes).</summary>
        public Action? BeforeStep { get; set; }
        public Action? AfterStep { get; set; }

        public void Reset()
        {
            _accum = 0;
            Time.fixedInterpolationFactor = 0f;
        }

        /// <summary>Accumulate one frame of <paramref name="unscaledFrameSeconds"/> and run the due fixed steps. Returns the number of steps run.</summary>
        public int Advance(double unscaledFrameSeconds)
        {
            double step = Time.FixedStep;
            if (Time.IsFrozen || !(unscaledFrameSeconds > 0)) return 0;

            double frame = Math.Min(unscaledFrameSeconds, Time.maximumDeltaTime);
            _accum += frame * Time.timeScale;

            int maxSteps = Time.maximumFixedStepsPerFrame;
            int steps = 0;
            if (_accum >= step)
            {
                Rigidbody.RestoreSimulatedPoses();
                while (_accum >= step && steps < maxSteps)
                {
                    BeforeStep?.Invoke();
                    Step(step);
                    AfterStep?.Invoke();
                    _accum -= step;
                    steps++;
                    step = Time.FixedStep;
                }
                if (_accum >= step) _accum %= step;
            }

            Time.fixedInterpolationFactor = step > 0 ? (float)Math.Clamp(_accum / step, 0.0, 1.0) : 0f;
            Rigidbody.InterpolatePoses(Time.fixedInterpolationFactor);
            return steps;
        }

        /// <summary>One simulation step: Start for new components, joints, 2D physics, FixedUpdate (3D bodies integrate here), fixed coroutines.</summary>
        public static void Step(double dt)
        {
            RuntimeLifecycle.FlushPendingStarts();
            Time.BeginFixedUpdate(dt);
            Time.SetInFixedStep(true);
            try
            {
                float fdt = Time.fixedDeltaTime;
                PhysicsCache.Tick();
                PhysicsJoint.SolveAll(fdt);
                Physics2D.Step(fdt);
                SceneService.TickActiveBehaviors(Profiler.ScriptPhase.FixedUpdate);
                CoroutineScheduler.TickFixed();
            }
            finally
            {
                Time.SetInFixedStep(false);
            }
        }
    }
}
