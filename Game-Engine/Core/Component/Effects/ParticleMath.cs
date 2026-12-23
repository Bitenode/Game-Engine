#nullable enable
using System;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>Over-lifetime curve stored as four keys at t = 0, 1/3, 2/3, 1 (piecewise linear).</summary>
    public static class ParticleCurve
    {
        /// <summary>Identity ramp: <c>Evaluate(Linear, t) == t</c> (start→end blend unchanged).</summary>
        public static readonly SN.Vector4 Linear = new(0f, 1f / 3f, 2f / 3f, 1f);

        /// <summary>Constant 1 (multiplier curves such as speed).</summary>
        public static readonly SN.Vector4 One = SN.Vector4.One;

        public static float Evaluate(SN.Vector4 keys, float t)
        {
            t = Math.Clamp(t, 0f, 1f) * 3f;
            if (t < 1f) return keys.X + (keys.Y - keys.X) * t;
            if (t < 2f) return keys.Y + (keys.Z - keys.Y) * (t - 1f);
            return keys.Z + (keys.W - keys.Z) * (t - 2f);
        }
    }

    public static class ParticleCollision
    {
        /// <summary>
        /// Plane <c>dot(n, p) = offset</c>. When <paramref name="pos"/> is behind the plane, push it back onto the
        /// surface and reflect the normal velocity scaled by <paramref name="bounce"/>; returns true on contact.
        /// </summary>
        public static bool ResolvePlane(ref SN.Vector3 pos, ref SN.Vector3 vel, SN.Vector3 normal, float offset, float bounce, float radius = 0f)
        {
            float lenSq = normal.LengthSquared();
            if (lenSq < 1e-12f) return false;
            var n = normal / MathF.Sqrt(lenSq);
            float d = SN.Vector3.Dot(n, pos) - offset - radius;
            if (d >= 0f) return false;
            pos -= n * d;
            float vn = SN.Vector3.Dot(vel, n);
            if (vn < 0f)
                vel -= n * (vn * (1f + Math.Clamp(bounce, 0f, 1f)));
            return true;
        }

        /// <summary>Reflect <paramref name="vel"/> off a surface normal with restitution <paramref name="bounce"/>.</summary>
        public static SN.Vector3 Reflect(SN.Vector3 vel, SN.Vector3 normal, float bounce)
        {
            float lenSq = normal.LengthSquared();
            if (lenSq < 1e-12f) return vel;
            var n = normal / MathF.Sqrt(lenSq);
            float vn = SN.Vector3.Dot(vel, n);
            return vn < 0f ? vel - n * (vn * (1f + Math.Clamp(bounce, 0f, 1f))) : vel;
        }
    }

    /// <summary>Per-emitter feature switch. Auto is on in Linear projects and keeps the legacy look (off) in Gamma.</summary>
    public enum ParticleFeatureMode { Auto, Off, On }

    public static class ParticleFeature
    {
        public static bool Resolve(ParticleFeatureMode mode, bool linearColorSpace)
            => mode == ParticleFeatureMode.On || (mode == ParticleFeatureMode.Auto && linearColorSpace);
    }

    /// <summary>Sprite-sheet frame selection over a particle's life (mirrors <c>Effects/Particle.vert.glsl</c>).</summary>
    public static class ParticleFlipbook
    {
        /// <summary>
        /// Frame shown at normalized age <paramref name="age01"/>, the next frame and the cross-fade weight toward it
        /// (0 when <paramref name="blend"/> is off or on the last frame). Frames run row-major from frame 0.
        /// </summary>
        public static void Evaluate(float age01, int cols, int rows, bool blend, out int frame0, out int frame1, out float weight)
        {
            int total = Math.Max(1, cols) * Math.Max(1, rows);
            float f = Math.Clamp(age01, 0f, 0.9999f) * total;
            frame0 = Math.Min((int)MathF.Floor(f), total - 1);
            frame1 = Math.Min(frame0 + 1, total - 1);
            weight = blend && frame1 != frame0 ? Math.Clamp(f - frame0, 0f, 1f) : 0f;
        }

        /// <summary>UV offset of <paramref name="frame"/>'s cell (cell size is 1/cols x 1/rows).</summary>
        public static SN.Vector2 CellOffset(int frame, int cols, int rows)
        {
            cols = Math.Max(1, cols);
            rows = Math.Max(1, rows);
            int row = frame / cols;
            return new SN.Vector2((frame - row * cols) / (float)cols, row / (float)rows);
        }
    }

    /// <summary>Soft-particle depth fade (mirrors <c>Effects/Particle.frag.glsl</c>).</summary>
    public static class ParticleSoftFade
    {
        /// <summary>Alpha multiplier from the view-depth gap between the scene and the particle, in meters.</summary>
        public static float Evaluate(float sceneEyeDepth, float particleEyeDepth, float fadeDistance)
            => fadeDistance <= 0f ? 1f : Math.Clamp((sceneEyeDepth - particleEyeDepth) / fadeDistance, 0f, 1f);
    }

    public static class ParticleSort
    {
        /// <summary>
        /// Fill <paramref name="order"/>[0..count) with particle indices sorted farthest-first from
        /// <paramref name="camPos"/>. <paramref name="keys"/> is scratch of at least <paramref name="count"/>.
        /// </summary>
        public static void BackToFront(ReadOnlySpan<SN.Vector3> positions, SN.Vector3 camPos, int[] order, float[] keys)
        {
            int count = positions.Length;
            for (int i = 0; i < count; i++)
            {
                order[i] = i;
                keys[i] = -SN.Vector3.DistanceSquared(positions[i], camPos);
            }
            Array.Sort(keys, order, 0, count);
        }
    }
}
