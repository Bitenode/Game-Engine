#nullable enable
#if WINDOWS && !XBOX_UWP
using System;
using System.IO;
using System.Threading;
using NAudio.Wave;

namespace Game_Engine.Core.Audio
{
    /// <summary>
    /// Mixer voice that decodes its file on a background thread into a ~2 s ring buffer instead of decoding
    /// the whole clip into memory. Opening the file also happens on that thread, so Play never blocks;
    /// the voice outputs silence until the first samples arrive.
    /// </summary>
    internal sealed class StreamingSoundSampleProvider : IAudioVoice
    {
        const int RingFrames = AudioClipCache.MixSampleRate * 2;
        const int DecodeFrames = 4096;
        const long OrphanTimeoutMs = 15000;

        readonly string _path;
        readonly float[] _ring = new float[RingFrames * 2];
        long _writtenFrames;
        long _readFrames;
        readonly AutoResetEvent _wake = new(false);

        float _volume, _pan, _pitch;
        volatile bool _loop, _paused, _stopped, _finished, _ready, _endOfFile;
        long _durationTicks;
        long _lastReadTick = Environment.TickCount64;

        // Audio-thread interpolation state.
        float _prevL, _prevR, _curL, _curR;
        double _phase = 2.0;

        public StreamingSoundSampleProvider(string absolutePath, float volume, float pitch, bool loop, string? mixerGroupName)
        {
            _path = absolutePath;
            _volume = Math.Clamp(volume, 0f, 2f);
            _pitch = Math.Clamp(pitch <= 0f ? 1f : pitch, 0.1f, 4f);
            _loop = loop;
            MixerGroupName = mixerGroupName;

            var thread = new Thread(DecodeLoop)
            {
                IsBackground = true,
                Name = "AudioStream " + Path.GetFileName(absolutePath),
                Priority = ThreadPriority.AboveNormal
            };
            thread.Start();
        }

        public WaveFormat WaveFormat => AudioClipCache.MixFormat;
        public string? MixerGroupName { get; }
        public TimeSpan Duration => TimeSpan.FromTicks(Interlocked.Read(ref _durationTicks));
        public bool IsReady => _ready;
        public bool IsAlive => !_stopped && !_finished;
        public bool IsPaused => _paused;

        public float Volume
        {
            get => Volatile.Read(ref _volume);
            set => Volatile.Write(ref _volume, Math.Clamp(float.IsFinite(value) ? value : 0f, 0f, 2f));
        }

        public float Pan
        {
            get => Volatile.Read(ref _pan);
            set => Volatile.Write(ref _pan, Math.Clamp(float.IsFinite(value) ? value : 0f, -1f, 1f));
        }

        public float Pitch
        {
            get => Volatile.Read(ref _pitch);
            set => Volatile.Write(ref _pitch, Math.Clamp(float.IsFinite(value) && value > 0f ? value : 1f, 0.1f, 4f));
        }

        public bool Loop
        {
            get => _loop;
            set => _loop = value;
        }

        public void Pause() => _paused = true;
        public void Resume() => _paused = false;

        public void Stop()
        {
            _stopped = true;
            _wake.Set();
        }

        void DecodeLoop()
        {
            IAudioStreamDecoder? decoder = null;
            try
            {
                decoder = AudioDecoders.Open(_path);
                Interlocked.Exchange(ref _durationTicks, decoder.TotalTime.Ticks);
                var provider = AudioDecoders.ToMixFormat(decoder);
                var chunk = new float[DecodeFrames * 2];
                _ready = true;
                bool readAnything = false;

                while (!_stopped)
                {
                    long free = RingFrames - (Volatile.Read(ref _writtenFrames) - Volatile.Read(ref _readFrames));
                    if (free < DecodeFrames)
                    {
                        // Paused voices are still read (as silence), so a long gap means the mixer dropped this voice.
                        if (Environment.TickCount64 - Interlocked.Read(ref _lastReadTick) > OrphanTimeoutMs)
                            break;
                        _wake.WaitOne(20);
                        continue;
                    }

                    int read = provider.Read(chunk.AsSpan());
                    read &= ~1;
                    if (read <= 0)
                    {
                        if (_loop && readAnything)
                        {
                            decoder.Rewind();
                            provider = AudioDecoders.ToMixFormat(decoder);
                            readAnything = false;
                            continue;
                        }
                        break;
                    }
                    readAnything = true;

                    long write = Volatile.Read(ref _writtenFrames);
                    int frames = read >> 1;
                    for (int f = 0; f < frames; f++)
                    {
                        int idx = (int)((write + f) % RingFrames) << 1;
                        float l = chunk[f << 1], r = chunk[(f << 1) + 1];
                        _ring[idx] = float.IsFinite(l) ? l : 0f;
                        _ring[idx + 1] = float.IsFinite(r) ? r : 0f;
                    }
                    Volatile.Write(ref _writtenFrames, write + frames);
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[AudioBackend] Streaming {Path.GetFileName(_path)} failed: {ex.Message}");
            }
            finally
            {
                _endOfFile = true;
                try { decoder?.Dispose(); } catch { }
            }
        }

        bool TryPopFrame(ref long readPos, long written, out float l, out float r)
        {
            if (readPos >= written)
            {
                l = r = 0f;
                return false;
            }
            int idx = (int)(readPos % RingFrames) << 1;
            l = _ring[idx];
            r = _ring[idx + 1];
            readPos++;
            return true;
        }

        public int Read(float[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public int Read(Span<float> buffer)
        {
            if (_stopped || _finished)
                return 0;

            Interlocked.Exchange(ref _lastReadTick, Environment.TickCount64);
            if (_paused || !_ready)
            {
                if (_endOfFile && !_ready)
                {
                    _finished = true;
                    return 0;
                }
                buffer.Clear();
                return buffer.Length;
            }

            float vol = Volatile.Read(ref _volume);
            float pan = Volatile.Read(ref _pan);
            double pitch = Volatile.Read(ref _pitch);
            float lGain = vol * Math.Clamp(1f - Math.Max(pan, 0f), 0f, 1f);
            float rGain = vol * Math.Clamp(1f + Math.Min(pan, 0f), 0f, 1f);

            long readPos = Volatile.Read(ref _readFrames);
            long written = Volatile.Read(ref _writtenFrames);

            int framesRequested = buffer.Length >> 1;
            int outIndex = 0;
            int frame = 0;
            bool drained = false;
            for (; frame < framesRequested; frame++)
            {
                while (_phase >= 1.0)
                {
                    if (!TryPopFrame(ref readPos, written, out float l, out float r))
                    {
                        written = Volatile.Read(ref _writtenFrames);
                        if (!TryPopFrame(ref readPos, written, out l, out r))
                        {
                            drained = true;
                            break;
                        }
                    }
                    _prevL = _curL; _prevR = _curR;
                    _curL = l; _curR = r;
                    _phase -= 1.0;
                }
                if (drained) break;

                float t = (float)_phase;
                buffer[outIndex++] = (_prevL + (_curL - _prevL) * t) * lGain;
                buffer[outIndex++] = (_prevR + (_curR - _prevR) * t) * rGain;
                _phase += pitch;
            }

            Volatile.Write(ref _readFrames, readPos);
            _wake.Set();

            if (drained)
            {
                if (_endOfFile && Volatile.Read(ref _writtenFrames) <= readPos)
                {
                    _finished = true;
                    return outIndex;
                }
                // Decoder fell behind: pad with silence rather than ending the voice.
                buffer.Slice(outIndex).Clear();
                return buffer.Length;
            }
            return outIndex;
        }
    }
}
#endif
