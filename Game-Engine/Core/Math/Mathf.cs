#nullable enable
using System;
using SN = System.Numerics;

namespace Game_Engine.Core
{
    /// <summary>Float math helpers for gameplay scripts.</summary>
    public static class Mathf
    {
        public const float PI = MathF.PI;
        public const float Deg2Rad = MathF.PI / 180f;
        public const float Rad2Deg = 180f / MathF.PI;
        public const float Epsilon = float.Epsilon;
        public const float Infinity = float.PositiveInfinity;
        public const float NegativeInfinity = float.NegativeInfinity;

        public static float Abs(float v) => MathF.Abs(v);
        public static int Abs(int v) => Math.Abs(v);
        public static float Sign(float v) => v >= 0f ? 1f : -1f;
        public static float Min(float a, float b) => a < b ? a : b;
        public static float Max(float a, float b) => a > b ? a : b;
        public static int Min(int a, int b) => a < b ? a : b;
        public static int Max(int a, int b) => a > b ? a : b;
        public static float Sqrt(float v) => MathF.Sqrt(v);
        public static float Pow(float v, float p) => MathF.Pow(v, p);
        public static float Exp(float v) => MathF.Exp(v);
        public static float Log(float v) => MathF.Log(v);
        public static float Log(float v, float b) => MathF.Log(v, b);
        public static float Log10(float v) => MathF.Log10(v);
        public static float Sin(float v) => MathF.Sin(v);
        public static float Cos(float v) => MathF.Cos(v);
        public static float Tan(float v) => MathF.Tan(v);
        public static float Asin(float v) => MathF.Asin(v);
        public static float Acos(float v) => MathF.Acos(v);
        public static float Atan(float v) => MathF.Atan(v);
        public static float Atan2(float y, float x) => MathF.Atan2(y, x);
        public static float Floor(float v) => MathF.Floor(v);
        public static float Ceil(float v) => MathF.Ceiling(v);
        public static float Round(float v) => MathF.Round(v);
        public static int FloorToInt(float v) => (int)MathF.Floor(v);
        public static int CeilToInt(float v) => (int)MathF.Ceiling(v);
        public static int RoundToInt(float v) => (int)MathF.Round(v);

        public static float Clamp(float v, float min, float max) => v < min ? min : v > max ? max : v;
        public static int Clamp(int v, int min, int max) => v < min ? min : v > max ? max : v;
        public static float Clamp01(float v) => v < 0f ? 0f : v > 1f ? 1f : v;

        public static float Lerp(float a, float b, float t) => a + (b - a) * Clamp01(t);
        public static float LerpUnclamped(float a, float b, float t) => a + (b - a) * t;
        public static float InverseLerp(float a, float b, float v) => MathF.Abs(b - a) < 1e-12f ? 0f : Clamp01((v - a) / (b - a));

        /// <summary>Lerp between angles in degrees along the shortest way.</summary>
        public static float LerpAngle(float a, float b, float t) => a + DeltaAngle(a, b) * Clamp01(t);

        /// <summary>Shortest signed difference from <paramref name="current"/> to <paramref name="target"/> in degrees (-180..180].</summary>
        public static float DeltaAngle(float current, float target)
        {
            float d = Repeat(target - current, 360f);
            return d > 180f ? d - 360f : d;
        }

        public static float MoveTowards(float current, float target, float maxDelta)
            => MathF.Abs(target - current) <= maxDelta ? target : current + MathF.Sign(target - current) * maxDelta;

        public static float MoveTowardsAngle(float current, float target, float maxDelta)
        {
            float d = DeltaAngle(current, target);
            if (-maxDelta < d && d < maxDelta) return target;
            return MoveTowards(current, current + d, maxDelta);
        }

        public static float SmoothStep(float from, float to, float t)
        {
            t = Clamp01(t);
            t = t * t * (3f - 2f * t);
            return from + (to - from) * t;
        }

        /// <summary>Critically damped spring toward <paramref name="target"/> (Game Programming Gems 4).</summary>
        public static float SmoothDamp(float current, float target, ref float currentVelocity, float smoothTime,
            float maxSpeed = float.PositiveInfinity, float deltaTime = -1f)
        {
            if (deltaTime < 0f) deltaTime = Time.deltaTime;
            smoothTime = MathF.Max(0.0001f, smoothTime);
            float omega = 2f / smoothTime;
            float x = omega * deltaTime;
            float exp = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
            float change = current - target;
            float original = target;
            float maxChange = maxSpeed * smoothTime;
            change = Clamp(change, -maxChange, maxChange);
            target = current - change;
            float temp = (currentVelocity + omega * change) * deltaTime;
            currentVelocity = (currentVelocity - omega * temp) * exp;
            float output = target + (change + temp) * exp;
            if (original - current > 0f == output > original)
            {
                output = original;
                currentVelocity = (output - original) / MathF.Max(deltaTime, 1e-6f);
            }
            return output;
        }

        /// <summary>Wraps <paramref name="t"/> into [0, length).</summary>
        public static float Repeat(float t, float length) => Clamp(t - MathF.Floor(t / length) * length, 0f, length);

        /// <summary>Bounces <paramref name="t"/> back and forth between 0 and <paramref name="length"/>.</summary>
        public static float PingPong(float t, float length)
        {
            t = Repeat(t, length * 2f);
            return length - MathF.Abs(t - length);
        }

        public static bool Approximately(float a, float b)
            => MathF.Abs(b - a) < MathF.Max(1e-6f * MathF.Max(MathF.Abs(a), MathF.Abs(b)), 1e-6f);

        public static bool IsPowerOfTwo(int v) => v > 0 && (v & (v - 1)) == 0;
        public static int NextPowerOfTwo(int v)
        {
            if (v <= 1) return 1;
            v--;
            v |= v >> 1; v |= v >> 2; v |= v >> 4; v |= v >> 8; v |= v >> 16;
            return v + 1;
        }

        public static float PerlinNoise(float x, float y)
        {
            // Classic 2D gradient noise remapped to roughly 0..1.
            int xi = (int)MathF.Floor(x), yi = (int)MathF.Floor(y);
            float xf = x - xi, yf = y - yi;
            float u = Fade(xf), v = Fade(yf);
            float n00 = Grad(Hash(xi, yi), xf, yf);
            float n10 = Grad(Hash(xi + 1, yi), xf - 1f, yf);
            float n01 = Grad(Hash(xi, yi + 1), xf, yf - 1f);
            float n11 = Grad(Hash(xi + 1, yi + 1), xf - 1f, yf - 1f);
            float nx0 = n00 + u * (n10 - n00);
            float nx1 = n01 + u * (n11 - n01);
            return Clamp01((nx0 + v * (nx1 - nx0)) * 0.7071f + 0.5f);
        }

        static float Fade(float t) => t * t * t * (t * (t * 6f - 15f) + 10f);

        static int Hash(int x, int y)
        {
            unchecked
            {
                int h = x * 374761393 + y * 668265263;
                h = (h ^ (h >> 13)) * 1274126177;
                return h ^ (h >> 16);
            }
        }

        static float Grad(int hash, float x, float y)
        {
            switch (hash & 7)
            {
                case 0: return x + y;
                case 1: return -x + y;
                case 2: return x - y;
                case 3: return -x - y;
                case 4: return x;
                case 5: return -x;
                case 6: return y;
                default: return -y;
            }
        }

        // Vector helpers that SN.Vector3 lacks.
        public static SN.Vector3 MoveTowards(SN.Vector3 current, SN.Vector3 target, float maxDistanceDelta)
        {
            var d = target - current;
            float len = d.Length();
            return len <= maxDistanceDelta || len < 1e-12f ? target : current + d / len * maxDistanceDelta;
        }

        public static SN.Vector3 ClampMagnitude(SN.Vector3 v, float maxLength)
        {
            float l2 = v.LengthSquared();
            return l2 > maxLength * maxLength ? v * (maxLength / MathF.Sqrt(l2)) : v;
        }

        /// <summary>Unsigned angle between two vectors in degrees.</summary>
        public static float Angle(SN.Vector3 from, SN.Vector3 to)
        {
            float denom = MathF.Sqrt(from.LengthSquared() * to.LengthSquared());
            if (denom < 1e-15f) return 0f;
            return MathF.Acos(Clamp(SN.Vector3.Dot(from, to) / denom, -1f, 1f)) * Rad2Deg;
        }
    }
}
