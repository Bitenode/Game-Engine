#nullable enable
using System;
using System.IO;

namespace Game_Engine.Core.Audio
{
    /// <summary>
    /// Decodes wav/ogg/mp3 (and flac/aiff where NAudio is available) to interleaved 16-bit PCM for OpenAL and Xbox fallbacks.
    /// Files with more than two channels keep only the first two.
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
                && PcmWav.TryLoad(path, out pcm, out sampleRate, out channels)
                && channels is 1 or 2)
                return true;

            try
            {
                using var decoder = AudioDecoders.Open(path);
                var floats = AudioDecoders.DecodeAll(decoder);
                int srcCh = Math.Max(1, decoder.Channels);
                sampleRate = decoder.SampleRate;
                channels = Math.Min(srcCh, 2);
                pcm = ToPcm16(floats, srcCh, channels);
                return pcm.Length > 0;
            }
            catch (Exception ex)
            {
                Log.Error($"[Audio] Failed to decode '{Path.GetFileName(path)}' ({ext}): {ex.Message}");
                pcm = Array.Empty<byte>();
                return false;
            }
        }

        /// <summary>Convert interleaved floats to 16-bit PCM, keeping the first <paramref name="outChannels"/> channels.</summary>
        public static byte[] ToPcm16(ReadOnlySpan<float> samples, int inChannels, int outChannels)
        {
            inChannels = Math.Max(1, inChannels);
            outChannels = Math.Clamp(outChannels, 1, inChannels);
            int frames = samples.Length / inChannels;
            var pcm = new byte[frames * outChannels * 2];
            int o = 0;
            for (int f = 0; f < frames; f++)
            {
                int baseIdx = f * inChannels;
                for (int c = 0; c < outChannels; c++)
                {
                    float v = samples[baseIdx + c];
                    if (!float.IsFinite(v)) v = 0f;
                    short s = (short)Math.Clamp((int)(v * 32767f), short.MinValue, short.MaxValue);
                    pcm[o++] = (byte)(s & 0xff);
                    pcm[o++] = (byte)((s >> 8) & 0xff);
                }
            }
            return pcm;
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
