#nullable enable
using System;
using System.IO;
#if !XBOX_UWP && !ANDROID
using NAudio.Wave;
#endif
#if WINDOWS && !XBOX_UWP
using NAudio.Wave.SampleProviders;
#endif

namespace Game_Engine.Core.Audio
{
    /// <summary>
    /// Pull decoder that yields interleaved float samples at the file's own sample rate and channel count.
    /// Not thread-safe: one reader thread at a time.
    /// </summary>
    public interface IAudioStreamDecoder : IDisposable
    {
        int SampleRate { get; }
        int Channels { get; }
        TimeSpan TotalTime { get; }

        /// <summary>Read up to <paramref name="count"/> samples (rounded down to whole frames). Returns 0 at the end.</summary>
        int Read(float[] buffer, int offset, int count);

        /// <summary>Seek back to the first sample (used for looping streams).</summary>
        void Rewind();
    }

    /// <summary>
    /// Opens the right decoder for an audio file. OGG Vorbis uses NVorbis and MP3 uses NLayer off Windows
    /// (both fully managed, so they work on Linux, macOS, Android and Xbox). Everything else goes through NAudio where available.
    /// </summary>
    public static class AudioDecoders
    {
        public static IAudioStreamDecoder Open(string path)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            switch (ext)
            {
                case ".ogg":
                case ".oga":
                    return new VorbisStreamDecoder(path);
                case ".mp3":
#if !XBOX_UWP && !ANDROID
                    if (OperatingSystem.IsWindows())
                    {
                        try { return new NAudioStreamDecoder(path); }
                        catch (Exception ex)
                        {
                            Log.Warning($"[Audio] Windows MP3 codec failed for {Path.GetFileName(path)} ({ex.Message}); using managed decoder.");
                        }
                    }
#endif
                    return new NLayerStreamDecoder(path);
                case ".wav":
                    if (!OperatingSystem.IsWindows() && PcmWav.TryLoad(path, out var pcm, out int rate, out int ch))
                        return new Pcm16StreamDecoder(pcm, rate, ch);
                    break;
            }
#if !XBOX_UWP && !ANDROID
            return new NAudioStreamDecoder(path);
#else
            if (ext == ".wav" && PcmWav.TryLoad(path, out var wavPcm, out int wavRate, out int wavCh))
                return new Pcm16StreamDecoder(wavPcm, wavRate, wavCh);
            throw new NotSupportedException($"'{ext}' audio is not supported on this platform. Use 16-bit .wav, .ogg or .mp3.");
#endif
        }

        /// <summary>Decode a whole file to interleaved float samples at its native rate and channel count.</summary>
        public static float[] DecodeAll(IAudioStreamDecoder decoder)
        {
            int channels = Math.Max(1, decoder.Channels);
            long estimate = (long)(Math.Max(0, decoder.TotalTime.TotalSeconds) * decoder.SampleRate * channels) + 4096;
            var data = new float[(int)Math.Clamp(estimate, 4096, 256L * 1024 * 1024)];
            int total = 0;
            int chunk = 4096 * channels;
            while (true)
            {
                if (data.Length - total < chunk)
                    Array.Resize(ref data, (int)Math.Min((long)data.Length * 2, int.MaxValue - 64));
                int read = decoder.Read(data, total, chunk);
                if (read <= 0) break;
                total += read;
            }
            for (int i = 0; i < total; i++)
                if (!float.IsFinite(data[i])) data[i] = 0f;
            if (total != data.Length) Array.Resize(ref data, total);
            return data;
        }

#if WINDOWS && !XBOX_UWP
        /// <summary>Decoder wrapped as a stereo, <see cref="AudioClipCache.MixSampleRate"/> sample provider for the shared mixer.</summary>
        internal static ISampleProvider ToMixFormat(IAudioStreamDecoder decoder)
        {
            ISampleProvider provider = new DecoderSampleProvider(decoder);
            if (provider.WaveFormat.Channels == 1)
                provider = new MonoToStereoSampleProvider(provider);
            else if (provider.WaveFormat.Channels != AudioClipCache.MixChannels)
                provider = new MultiplexingSampleProvider(new[] { provider }, AudioClipCache.MixChannels);

            if (provider.WaveFormat.SampleRate != AudioClipCache.MixSampleRate)
                provider = new WdlResamplingSampleProvider(provider, AudioClipCache.MixSampleRate);
            return provider;
        }

        sealed class DecoderSampleProvider : ISampleProvider
        {
            readonly IAudioStreamDecoder _decoder;
            float[] _scratch = Array.Empty<float>();

            public DecoderSampleProvider(IAudioStreamDecoder decoder)
            {
                _decoder = decoder;
                WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(Math.Max(1, decoder.SampleRate), Math.Max(1, decoder.Channels));
            }

            public WaveFormat WaveFormat { get; }

            public int Read(float[] buffer, int offset, int count) => _decoder.Read(buffer, offset, count);

            public int Read(Span<float> buffer)
            {
                if (_scratch.Length < buffer.Length) _scratch = new float[buffer.Length];
                int read = _decoder.Read(_scratch, 0, buffer.Length);
                if (read > 0) _scratch.AsSpan(0, read).CopyTo(buffer);
                return Math.Max(0, read);
            }
        }
#endif
    }

    sealed class VorbisStreamDecoder : IAudioStreamDecoder
    {
        readonly NVorbis.VorbisReader _reader;

        public VorbisStreamDecoder(string path)
        {
            _reader = new NVorbis.VorbisReader(path);
            if (_reader.Channels <= 0 || _reader.SampleRate <= 0)
            {
                _reader.Dispose();
                throw new InvalidDataException("Not a valid Ogg Vorbis stream.");
            }
        }

        public int SampleRate => _reader.SampleRate;
        public int Channels => _reader.Channels;
        public TimeSpan TotalTime => _reader.TotalTime;

        public int Read(float[] buffer, int offset, int count)
        {
            count -= count % Channels;
            if (count <= 0) return 0;
            return _reader.ReadSamples(buffer, offset, count);
        }

        public void Rewind() => _reader.SeekTo(0L, SeekOrigin.Begin);
        public void Dispose() => _reader.Dispose();
    }

    sealed class NLayerStreamDecoder : IAudioStreamDecoder
    {
        readonly NLayer.MpegFile _file;

        public NLayerStreamDecoder(string path)
        {
            _file = new NLayer.MpegFile(path);
            if (_file.Channels <= 0 || _file.SampleRate <= 0)
            {
                _file.Dispose();
                throw new InvalidDataException("Not a valid MP3 stream.");
            }
        }

        public int SampleRate => _file.SampleRate;
        public int Channels => _file.Channels;
        public TimeSpan TotalTime => _file.Duration;

        public int Read(float[] buffer, int offset, int count)
        {
            count -= count % Channels;
            if (count <= 0) return 0;
            return _file.ReadSamples(buffer, offset, count);
        }

        public void Rewind() => _file.Time = TimeSpan.Zero;
        public void Dispose() => _file.Dispose();
    }

    sealed class Pcm16StreamDecoder : IAudioStreamDecoder
    {
        readonly byte[] _pcm;
        int _byteOffset;

        public Pcm16StreamDecoder(byte[] pcm, int sampleRate, int channels)
        {
            _pcm = pcm;
            SampleRate = Math.Max(1, sampleRate);
            Channels = Math.Max(1, channels);
        }

        public int SampleRate { get; }
        public int Channels { get; }
        public TimeSpan TotalTime => TimeSpan.FromSeconds(_pcm.Length / 2.0 / Channels / SampleRate);

        public int Read(float[] buffer, int offset, int count)
        {
            count -= count % Channels;
            int available = (_pcm.Length - _byteOffset) / 2;
            int n = Math.Min(count, available - available % Channels);
            for (int i = 0; i < n; i++)
            {
                short s = (short)(_pcm[_byteOffset] | (_pcm[_byteOffset + 1] << 8));
                buffer[offset + i] = s / 32768f;
                _byteOffset += 2;
            }
            return Math.Max(0, n);
        }

        public void Rewind() => _byteOffset = 0;
        public void Dispose() { }
    }

#if !XBOX_UWP && !ANDROID
    sealed class NAudioStreamDecoder : IAudioStreamDecoder
    {
        readonly AudioFileReader _reader;

        public NAudioStreamDecoder(string path)
        {
            _reader = new AudioFileReader(path);
        }

        public int SampleRate => _reader.WaveFormat.SampleRate;
        public int Channels => _reader.WaveFormat.Channels;
        public TimeSpan TotalTime => _reader.TotalTime;

        public int Read(float[] buffer, int offset, int count)
        {
            count -= count % Math.Max(1, Channels);
            if (count <= 0) return 0;
            return _reader.Read(buffer.AsSpan(offset, count));
        }

        public void Rewind() => _reader.Position = 0;
        public void Dispose() => _reader.Dispose();
    }
#endif
}
