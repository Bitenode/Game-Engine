#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using SN = System.Numerics;

namespace Game_Engine.Core.Audio
{
    /// <summary>How an <see cref="Component.AudioSource"/> gets quieter with distance.</summary>
    public enum AudioRolloffMode
    {
        /// <summary>Full volume up to MinDistance, then a straight line down to silence at MaxDistance.</summary>
        Linear,
        /// <summary>Inverse-distance (MinDistance / distance), like real sound. Holds its last value beyond MaxDistance.</summary>
        Logarithmic,
        /// <summary>Volume from <see cref="Component.AudioSource.CustomRolloffCurve"/>, sampled at distance / MaxDistance.</summary>
        Custom
    }

    /// <summary>Whether a clip is fully decoded into memory or streamed from disk while it plays.</summary>
    public enum AudioClipLoadMode
    {
        /// <summary>Stream big files (see <see cref="AudioLoadPolicy"/>), decode the rest.</summary>
        Auto,
        /// <summary>Decode the whole clip into memory once (best for short, frequently played sounds).</summary>
        DecompressOnLoad,
        /// <summary>Decode while playing from a small buffer (best for music and long ambience).</summary>
        Streaming
    }

    /// <summary>Decides when <see cref="AudioClipLoadMode.Auto"/> streams a clip.</summary>
    public static class AudioLoadPolicy
    {
        /// <summary>Compressed files (ogg, mp3, flac, ...) larger than this stream. 1 MB is about a minute at 128 kbps.</summary>
        public static long AutoStreamCompressedBytes { get; set; } = 1L * 1024 * 1024;

        /// <summary>Uncompressed files (wav, aiff) larger than this stream. 10 MB is about a minute of 16-bit stereo.</summary>
        public static long AutoStreamPcmBytes { get; set; } = 10L * 1024 * 1024;

        public static bool IsUncompressed(string path)
        {
            var ext = System.IO.Path.GetExtension(path);
            return ext.Equals(".wav", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".aif", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".aiff", StringComparison.OrdinalIgnoreCase);
        }

        public static bool ShouldStream(AudioClipLoadMode mode, string path, long fileBytes)
        {
            switch (mode)
            {
                case AudioClipLoadMode.Streaming: return true;
                case AudioClipLoadMode.DecompressOnLoad: return false;
                default:
                    long threshold = IsUncompressed(path) ? AutoStreamPcmBytes : AutoStreamCompressedBytes;
                    return fileBytes > threshold;
            }
        }

        public static bool ShouldStream(AudioClipLoadMode mode, string absolutePath)
        {
            if (mode != AudioClipLoadMode.Auto) return mode == AudioClipLoadMode.Streaming;
            long size;
            try { size = new System.IO.FileInfo(absolutePath).Length; }
            catch { return false; }
            return ShouldStream(mode, absolutePath, size);
        }
    }

    /// <summary>
    /// Piecewise-linear volume curve for <see cref="AudioRolloffMode.Custom"/>.
    /// Text form is comma-separated <c>distance:volume</c> pairs with distance normalized to 0..1 of MaxDistance,
    /// e.g. <c>"0:1, 0.25:0.6, 1:0"</c>.
    /// </summary>
    public sealed class AudioRolloffCurve
    {
        public const string DefaultText = "0:1, 0.1:0.6, 0.35:0.2, 1:0";

        readonly float[] _t;
        readonly float[] _v;

        public int KeyCount => _t.Length;

        public AudioRolloffCurve(IEnumerable<(float t, float volume)> keys)
        {
            var list = new List<(float t, float v)>();
            foreach (var (t, v) in keys)
            {
                if (!float.IsFinite(t) || !float.IsFinite(v)) continue;
                list.Add((Math.Clamp(t, 0f, 1f), Math.Max(0f, v)));
            }
            list.Sort((a, b) => a.t.CompareTo(b.t));
            _t = new float[list.Count];
            _v = new float[list.Count];
            for (int i = 0; i < list.Count; i++) { _t[i] = list[i].t; _v[i] = list[i].v; }
        }

        /// <summary>Parse <c>"t:v, t:v"</c> (also accepts ';' or whitespace between keys). Bad keys are skipped.</summary>
        public static AudioRolloffCurve Parse(string? text)
        {
            var keys = new List<(float, float)>();
            if (!string.IsNullOrWhiteSpace(text))
            {
                foreach (var raw in text.Split(new[] { ',', ';', '\n', '\r', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int colon = raw.IndexOf(':');
                    if (colon <= 0 || colon >= raw.Length - 1) continue;
                    if (float.TryParse(raw.AsSpan(0, colon), NumberStyles.Float, CultureInfo.InvariantCulture, out float t)
                        && float.TryParse(raw.AsSpan(colon + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out float v))
                        keys.Add((t, v));
                }
            }
            return new AudioRolloffCurve(keys);
        }

        /// <summary>Volume at normalized distance <paramref name="t"/>. With no keys this is a straight 1 → 0 line.</summary>
        public float Evaluate(float t)
        {
            t = Math.Clamp(float.IsFinite(t) ? t : 1f, 0f, 1f);
            int n = _t.Length;
            if (n == 0) return 1f - t;
            if (t <= _t[0]) return _v[0];
            if (t >= _t[n - 1]) return _v[n - 1];
            for (int i = 1; i < n; i++)
            {
                if (t > _t[i]) continue;
                float span = _t[i] - _t[i - 1];
                if (span <= 1e-6f) return _v[i];
                float f = (t - _t[i - 1]) / span;
                return _v[i - 1] + (_v[i] - _v[i - 1]) * f;
            }
            return _v[n - 1];
        }

        public override string ToString()
        {
            var parts = new string[_t.Length];
            for (int i = 0; i < _t.Length; i++)
                parts[i] = _t[i].ToString("0.###", CultureInfo.InvariantCulture) + ":" + _v[i].ToString("0.###", CultureInfo.InvariantCulture);
            return string.Join(", ", parts);
        }
    }

    /// <summary>Distance attenuation, stereo pan and Doppler math shared by every audio backend.</summary>
    public static class AudioSpatial
    {
        /// <summary>Speed of sound in world units (meters) per second.</summary>
        public const float SpeedOfSound = 343f;

        /// <summary>Doppler never shifts pitch beyond one octave either way.</summary>
        public const float MinDopplerPitch = 0.5f;
        public const float MaxDopplerPitch = 2f;

        /// <summary>Distance gain in 0..1.</summary>
        public static float Rolloff(AudioRolloffMode mode, float distance, float minDistance, float maxDistance, AudioRolloffCurve? curve = null)
        {
            if (!float.IsFinite(distance)) return 0f;
            distance = Math.Max(0f, distance);
            float min = Math.Max(0f, float.IsFinite(minDistance) ? minDistance : 0f);
            float max = Math.Max(min, float.IsFinite(maxDistance) ? maxDistance : min);

            switch (mode)
            {
                case AudioRolloffMode.Logarithmic:
                {
                    float reference = Math.Max(min, 0.01f);
                    float d = Math.Clamp(distance, reference, Math.Max(reference, max));
                    return Math.Clamp(reference / d, 0f, 1f);
                }
                case AudioRolloffMode.Custom:
                {
                    float t = max > 1e-4f ? distance / max : 1f;
                    return Math.Clamp((curve ?? s_defaultCurve).Evaluate(t), 0f, 1f);
                }
                default:
                {
                    if (distance <= min) return 1f;
                    float t = Math.Clamp((distance - min) / Math.Max(max - min, 0.001f), 0f, 1f);
                    return 1f - t;
                }
            }
        }

        static readonly AudioRolloffCurve s_defaultCurve = AudioRolloffCurve.Parse(AudioRolloffCurve.DefaultText);

        /// <summary>
        /// Stereo pan (-1 left .. +1 right) for a source at <paramref name="sourcePos"/>.
        /// <paramref name="spreadDegrees"/> follows Unity: 0 = point source, 180 = no panning, 360 = mirrored.
        /// </summary>
        public static float Pan(SN.Vector3 sourcePos, SN.Vector3 listenerPos, SN.Vector3 listenerRight, float spatialBlend, float spreadDegrees)
        {
            if (spatialBlend <= 0f) return 0f;
            var toSource = sourcePos - listenerPos;
            float len = toSource.Length();
            if (len < 0.001f || !float.IsFinite(len)) return 0f;
            float rightLen = listenerRight.Length();
            if (rightLen < 1e-6f || !float.IsFinite(rightLen)) return 0f;

            float pan = SN.Vector3.Dot(toSource / len, listenerRight / rightLen);
            return Math.Clamp(pan * SpreadPanScale(spreadDegrees) * Math.Clamp(spatialBlend, 0f, 1f), -1f, 1f);
        }

        /// <summary>Multiplier applied to the directional pan for a given spread angle.</summary>
        public static float SpreadPanScale(float spreadDegrees)
        {
            if (!float.IsFinite(spreadDegrees)) return 1f;
            return Math.Clamp(1f - Math.Clamp(spreadDegrees, 0f, 360f) / 180f, -1f, 1f);
        }

        /// <summary>
        /// Doppler pitch multiplier. Velocities are in world units per second; positive approach raises pitch.
        /// <paramref name="dopplerLevel"/> scales both velocities (0 = off, 1 = physical).
        /// </summary>
        public static float DopplerPitch(
            SN.Vector3 sourcePos, SN.Vector3 sourceVelocity,
            SN.Vector3 listenerPos, SN.Vector3 listenerVelocity,
            float dopplerLevel, float speedOfSound = SpeedOfSound)
        {
            if (!(dopplerLevel > 1e-4f) || !float.IsFinite(dopplerLevel) || !(speedOfSound > 1e-3f)) return 1f;
            var toSource = sourcePos - listenerPos;
            float dist = toSource.Length();
            if (dist < 1e-4f || !float.IsFinite(dist)) return 1f;
            var dir = toSource / dist;

            float c = speedOfSound;
            float listenerApproach = SN.Vector3.Dot(listenerVelocity, dir) * dopplerLevel;
            float sourceApproach = -SN.Vector3.Dot(sourceVelocity, dir) * dopplerLevel;
            if (!float.IsFinite(listenerApproach) || !float.IsFinite(sourceApproach)) return 1f;

            listenerApproach = Math.Clamp(listenerApproach, -0.95f * c, 0.95f * c);
            sourceApproach = Math.Clamp(sourceApproach, -0.95f * c, 0.95f * c);

            float pitch = (c + listenerApproach) / (c - sourceApproach);
            return Math.Clamp(float.IsFinite(pitch) ? pitch : 1f, MinDopplerPitch, MaxDopplerPitch);
        }
    }
}
