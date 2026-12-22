#nullable enable
using System;
using SN = System.Numerics;

namespace Game_Engine.Core
{
    /// <summary>
    /// Seedable random helpers for gameplay scripts. Named <c>Rand</c> so scripts that
    /// import both <c>System</c> and <c>Game_Engine.Core</c> keep using <see cref="System.Random"/> unambiguously.
    /// Main-thread use; create your own <see cref="System.Random"/> for worker threads.
    /// </summary>
    public static class Rand
    {
        static System.Random s_rng = new();

        /// <summary>Reseed the shared generator (same seed → same sequence).</summary>
        public static void InitState(int seed) => s_rng = new System.Random(seed);

        /// <summary>Uniform in [0, 1].</summary>
        public static float value => (float)s_rng.NextDouble();

        /// <summary>Uniform float in [min, max].</summary>
        public static float Range(float min, float max) => min + (max - min) * value;

        /// <summary>Uniform int in [min, max) — max is exclusive, like Unity.</summary>
        public static int Range(int min, int max) => max <= min ? min : s_rng.Next(min, max);

        public static bool Chance(float probability) => s_rng.NextDouble() < probability;

        public static SN.Vector3 onUnitSphere
        {
            get
            {
                float z = Range(-1f, 1f);
                float a = Range(0f, MathF.PI * 2f);
                float r = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
                return new SN.Vector3(r * MathF.Cos(a), r * MathF.Sin(a), z);
            }
        }

        public static SN.Vector3 insideUnitSphere => onUnitSphere * MathF.Cbrt((float)s_rng.NextDouble());

        public static SN.Vector2 insideUnitCircle
        {
            get
            {
                float a = Range(0f, MathF.PI * 2f);
                float r = MathF.Sqrt((float)s_rng.NextDouble());
                return new SN.Vector2(r * MathF.Cos(a), r * MathF.Sin(a));
            }
        }

        /// <summary>Uniformly distributed rotation.</summary>
        public static SN.Quaternion rotation
        {
            get
            {
                float u1 = (float)s_rng.NextDouble(), u2 = (float)s_rng.NextDouble() * MathF.PI * 2f, u3 = (float)s_rng.NextDouble() * MathF.PI * 2f;
                float a = MathF.Sqrt(1f - u1), b = MathF.Sqrt(u1);
                return new SN.Quaternion(a * MathF.Sin(u2), a * MathF.Cos(u2), b * MathF.Sin(u3), b * MathF.Cos(u3));
            }
        }

        /// <summary>Random element of a non-empty list.</summary>
        public static T Pick<T>(System.Collections.Generic.IReadOnlyList<T> items)
        {
            if (items == null || items.Count == 0) throw new ArgumentException("Pick needs at least one item.", nameof(items));
            return items[s_rng.Next(items.Count)];
        }
    }
}
