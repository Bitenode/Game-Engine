#nullable enable
using System;
using System.IO;
#if !XBOX_UWP && !ANDROID
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
#endif

namespace Game_Engine.Core.Audio
{
    /// <summary>
    /// Decodes wav/ogg/mp3/flac to interleaved 16-bit PCM for OpenAL and Xbox fallbacks.
    /// Uses NAudio when the package is referenced; WAV is always handled by the built-in reader.
    /// </summary>
    public static class AudioPcmDecoder
    {
        public static bool TryLoadPcm16(string path, out byte[] pcm, out int sampleRate, out int channels)
        {
            pcm = Array.Empty<byte>();
            sampleRate = 44100;
            channels = 2;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return false;

            var ext = Path.GetExtension(path);
            if (string.Equals(ext, ".wav", StringComparison.OrdinalIgnoreCase)
                && PcmWav.TryLoad(path, out pcm, out sampleRate, out channels))
                return true;

#if !XBOX_UWP && !ANDROID
            try
            {
                using var reader = new AudioFileReader(path);
                ISampleProvider provider = reader;
                channels = Math.Clamp(reader.WaveFormat.Channels, 1, 2);
                if (reader.WaveFormat.Channels > 2)
                    provider = new MultiplexingSampleProvider(new[] { provider }, 2);
                else if (reader.WaveFormat.Channels == 1)
                    channels = 1;

                sampleRate = reader.WaveFormat.SampleRate;
                var floats = new System.Collections.Generic.List<float>(
                    (int)Math.Clamp(reader.TotalTime.TotalSeconds * sampleRate * channels + 4096, 4096, 32 * 1024 * 1024));
                var chunk = new float[8192];
                int read;
                while ((read = provider.Read(chunk)) > 0)
                {
                    for (int i = 0; i < read; i++)
                        floats.Add(chunk[i]);
                }
                if (floats.Count == 0) return false;
                pcm = new byte[floats.Count * 2];
                for (int i = 0; i < floats.Count; i++)
                {
                    short s = (short)Math.Clamp((int)(floats[i] * 32767f), short.MinValue, short.MaxValue);
                    pcm[i * 2] = (byte)(s & 0xff);
                    pcm[i * 2 + 1] = (byte)((s >> 8) & 0xff);
                }
                return true;
            }
            catch (Exception ex)
            {
                Log.Error($"[Audio] Failed to decode '{Path.GetFileName(path)}': {ex.Message}");
                return false;
            }
#else
            if (!string.Equals(ext, ".wav", StringComparison.OrdinalIgnoreCase))
            {
                Log.Error($"[Audio] Could not decode '{Path.GetFileName(path)}' ({ext}) on this platform. Convert the clip to 16-bit PCM WAV.");
            }
            return false;
#endif
        }

        /// <summary>Write 16-bit PCM to a temporary WAV file (Xbox AudioGraph fallback).</summary>
        public static string? WriteTempWav(byte[] pcm, int sampleRate, int channels)
        {
            try
            {
                string path = Path.Combine(Path.GetTempPath(), "ge_audio_" + Guid.NewGuid().ToString("N") + ".wav");
                using var fs = File.Create(path);
                using var bw = new BinaryWriter(fs);
                int dataSize = pcm.Length;
                int byteRate = sampleRate * channels * 2;
                bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(36 + dataSize);
                bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
                bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
                bw.Write(16);
                bw.Write((short)1);
                bw.Write((short)channels);
                bw.Write(sampleRate);
                bw.Write(byteRate);
                bw.Write((short)(channels * 2));
                bw.Write((short)16);
                bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
                bw.Write(dataSize);
                bw.Write(pcm);
                return path;
            }
            catch (Exception ex)
            {
                Log.Warning("[Audio] Could not write temp WAV: " + ex.Message);
                return null;
            }
        }
    }
}
