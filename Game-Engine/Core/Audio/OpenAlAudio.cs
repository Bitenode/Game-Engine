#nullable enable
#if !WINDOWS
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Game_Engine.Core;

/// <summary>
/// OpenAL playback for Linux/macOS/Android player builds.
/// Decodes wav/ogg/mp3 to 16-bit PCM via <see cref="Audio.AudioDecoders"/> on the thread pool (cached per file),
/// or streams long clips through a small queue of buffers.
/// Per-group DSP effects / ReverbZone wet-mix processing are not applied
/// (mixer group volume and mute are honored). Only mono clips are panned (OpenAL does not position stereo buffers).
/// </summary>
static class OpenAlAudio
{
    const int AL_SOURCE_RELATIVE = 0x202;
    const int AL_PITCH = 0x1003;
    const int AL_POSITION = 0x1004;
    const int AL_LOOPING = 0x1007;
    const int AL_BUFFER = 0x1009;
    const int AL_GAIN = 0x100A;
    const int AL_SOURCE_STATE = 0x1010;
    const int AL_PLAYING = 0x1012;
    const int AL_PAUSED = 0x1013;
    const int AL_BUFFERS_QUEUED = 0x1015;
    const int AL_BUFFERS_PROCESSED = 0x1016;
    const int AL_ROLLOFF_FACTOR = 0x1021;
    const int StreamBufferCount = 4;

    static readonly object s_lock = new();
    static IntPtr s_device, s_context;
    static bool s_ready, s_failed;
    static readonly Dictionary<uint, Voice> s_voices = new();

    sealed class Voice
    {
        public uint Source;
        public uint[] Buffers = Array.Empty<uint>();
        public bool Streaming;
        public volatile bool Loading = true;
        public volatile bool Finished;
        public volatile bool PauseRequested;
        public volatile bool Loop;
        public AudioHandle? Handle;
    }

    sealed record PcmClip(byte[] Pcm, int SampleRate, int Channels)
    {
        public TimeSpan Duration => TimeSpan.FromSeconds(Pcm.Length / 2.0 / Math.Max(1, Channels) / Math.Max(1, SampleRate));
    }

    static readonly Dictionary<string, Task<PcmClip?>> s_pcmCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly LinkedList<string> s_pcmOrder = new();
    static long s_pcmBytes;
    const long PcmCacheBudget = 128L * 1024 * 1024;

    public static void Ensure()
    {
        lock (s_lock)
        {
            if (s_ready || s_failed) return;
            try
            {
                s_device = alcOpenDevice(null);
                if (s_device == IntPtr.Zero)
                {
                    s_failed = true;
                    Log.Error("[Audio] OpenAL could not open a playback device. Audio is disabled. On Android, ship libopenal.so with the APK or install OpenAL on the device.");
                    return;
                }
                s_context = alcCreateContext(s_device, IntPtr.Zero);
                if (s_context == IntPtr.Zero)
                {
                    s_failed = true;
                    Log.Error("[Audio] OpenAL failed to create a context. Audio is disabled.");
                    return;
                }
                alcMakeContextCurrent(s_context);
                s_ready = true;
            }
            catch (Exception ex)
            {
                s_failed = true;
                Log.Error("[Audio] OpenAL init failed: " + ex.Message + ". Audio is disabled.");
            }
        }
    }

    public static void Shutdown()
    {
        lock (s_lock)
        {
            if (!s_ready) return;
            try
            {
                foreach (var v in s_voices.Values)
                {
                    try { DeleteVoiceLocked(v); } catch { }
                }
                s_voices.Clear();

                alcMakeContextCurrent(IntPtr.Zero);
                if (s_context != IntPtr.Zero) alcDestroyContext(s_context);
                if (s_device != IntPtr.Zero) alcCloseDevice(s_device);
            }
            catch { }
            s_ready = false;
            s_context = IntPtr.Zero;
            s_device = IntPtr.Zero;
            s_pcmCache.Clear();
            s_pcmOrder.Clear();
            s_pcmBytes = 0;
        }
    }

    /// <summary>Decode in the background and keep the PCM for later plays of the same file.</summary>
    public static void Preload(string path) => _ = GetPcmAsync(path);

    public static void ClearCache()
    {
        lock (s_lock)
        {
            s_pcmCache.Clear();
            s_pcmOrder.Clear();
            s_pcmBytes = 0;
        }
    }

    static Task<PcmClip?> GetPcmAsync(string path)
    {
        string key;
        try { key = Path.GetFullPath(path) + "|" + File.GetLastWriteTimeUtc(path).Ticks; }
        catch { return Task.FromResult<PcmClip?>(null); }

        lock (s_lock)
        {
            if (s_pcmCache.TryGetValue(key, out var existing))
            {
                if (existing.IsCompleted && existing.Result == null)
                    s_pcmCache.Remove(key);
                else
                    return existing;
            }

            var task = Task.Run(() =>
            {
                if (!Audio.AudioPcmDecoder.TryLoadPcm16(path, out var pcm, out int rate, out int ch))
                    return (PcmClip?)null;
                var clip = new PcmClip(pcm, rate, ch);
                lock (s_lock)
                {
                    s_pcmBytes += pcm.Length;
                    s_pcmOrder.AddLast(key);
                    while (s_pcmBytes > PcmCacheBudget && s_pcmOrder.Count > 1)
                    {
                        var oldest = s_pcmOrder.First!.Value;
                        s_pcmOrder.RemoveFirst();
                        if (s_pcmCache.Remove(oldest, out var evicted) && evicted.IsCompletedSuccessfully && evicted.Result != null)
                            s_pcmBytes -= evicted.Result.Pcm.Length;
                    }
                }
                return clip;
            });
            s_pcmCache[key] = task;
            return task;
        }
    }

    public static bool TryPlay(
        string path,
        float volume,
        float pitch,
        bool loop,
        Audio.AudioMixerGroup? mixerGroup,
        bool stream,
        out AudioHandle? handle)
    {
        handle = null;
        Ensure();
        if (!s_ready) return false;

        float effectiveVolume = volume * (mixerGroup?.EffectiveVolume ?? Audio.AudioMixer.Master.EffectiveVolume);
        float clampedPitch = Math.Clamp(pitch <= 0f ? 1f : pitch, 0.1f, 3f);

        Voice voice;
        lock (s_lock)
        {
            if (!s_ready) return false;
            alGenSources(1, out uint src);
            alSourcef(src, AL_GAIN, Math.Clamp(effectiveVolume, 0f, 1f));
            alSourcef(src, AL_PITCH, clampedPitch);
            // Attenuation is computed by AudioSource; keep OpenAL's own distance model out of it.
            alSourcei(src, AL_SOURCE_RELATIVE, 1);
            alSourcef(src, AL_ROLLOFF_FACTOR, 0f);
            alSource3f(src, AL_POSITION, 0f, 0f, -1f);
            voice = new Voice { Source = src, Streaming = stream, Loop = loop };
            s_voices[src] = voice;
        }

        handle = new AudioHandle(voice.Source, volume, clampedPitch, loop, stream, mixerGroup);
        voice.Handle = handle;

        if (stream)
        {
            var thread = new Thread(() => StreamLoop(voice, path))
            {
                IsBackground = true,
                Name = "AudioStream " + Path.GetFileName(path)
            };
            thread.Start();
        }
        else
        {
            var pcmTask = GetPcmAsync(path);
            if (pcmTask.IsCompleted) AttachStatic(voice, pcmTask, path);
            else pcmTask.ContinueWith(t => AttachStatic(voice, t, path), TaskContinuationOptions.ExecuteSynchronously);
        }
        return true;
    }

    static void AttachStatic(Voice voice, Task<PcmClip?> task, string path)
    {
        var clip = task.IsCompletedSuccessfully ? task.Result : null;
        lock (s_lock)
        {
            if (!s_ready || !s_voices.ContainsKey(voice.Source)) return;
            if (clip == null)
            {
                Log.Error($"[AudioBackend] OpenAL could not decode '{Path.GetFileName(path)}'. Playback failed.");
                voice.Finished = true;
                voice.Loading = false;
                return;
            }

            alGenBuffers(1, out uint buf);
            int format = clip.Channels == 1 ? 0x1101 : 0x1103; // AL_FORMAT_MONO16 / STEREO16
            var gch = GCHandle.Alloc(clip.Pcm, GCHandleType.Pinned);
            try { alBufferData(buf, format, gch.AddrOfPinnedObject(), clip.Pcm.Length, clip.SampleRate); }
            finally { gch.Free(); }

            voice.Buffers = new[] { buf };
            alSourcei(voice.Source, AL_BUFFER, (int)buf);
            alSourcei(voice.Source, AL_LOOPING, voice.Loop ? 1 : 0);
            voice.Handle?.SetDuration(clip.Duration);
            voice.Loading = false;
            if (!voice.PauseRequested) alSourcePlay(voice.Source);
        }
    }

    static void StreamLoop(Voice voice, string path)
    {
        Audio.IAudioStreamDecoder? decoder = null;
        try
        {
            decoder = Audio.AudioDecoders.Open(path);
            int inCh = Math.Max(1, decoder.Channels);
            int outCh = Math.Min(inCh, 2);
            int rate = decoder.SampleRate;
            int format = outCh == 1 ? 0x1101 : 0x1103;
            var floats = new float[Math.Max(1024, rate / 4) * inCh];
            voice.Handle?.SetDuration(decoder.TotalTime);
            bool eof = false;

            byte[] NextChunk()
            {
                int total = 0;
                bool rewound = false;
                while (total < floats.Length)
                {
                    int read = decoder.Read(floats, total, floats.Length - total);
                    if (read > 0) { total += read; rewound = false; continue; }
                    if (voice.Loop && !rewound)
                    {
                        decoder.Rewind();
                        rewound = true;
                        continue;
                    }
                    eof = true;
                    break;
                }
                return Audio.AudioPcmDecoder.ToPcm16(floats.AsSpan(0, total), inCh, outCh);
            }

            void Upload(uint buf, byte[] pcm)
            {
                var gch = GCHandle.Alloc(pcm, GCHandleType.Pinned);
                try { alBufferData(buf, format, gch.AddrOfPinnedObject(), pcm.Length, rate); }
                finally { gch.Free(); }
            }

            var primed = new List<byte[]>();
            for (int i = 0; i < StreamBufferCount && !eof; i++)
            {
                var pcm = NextChunk();
                if (pcm.Length > 0) primed.Add(pcm);
            }

            lock (s_lock)
            {
                if (!s_ready || !s_voices.ContainsKey(voice.Source)) return;
                var bufs = new uint[StreamBufferCount];
                alGenBuffersArray(StreamBufferCount, bufs);
                voice.Buffers = bufs;
                for (int i = 0; i < primed.Count; i++)
                {
                    Upload(bufs[i], primed[i]);
                    var one = new[] { bufs[i] };
                    alSourceQueueBuffers(voice.Source, 1, one);
                }
                voice.Loading = false;
                if (primed.Count == 0) { voice.Finished = true; return; }
                if (!voice.PauseRequested) alSourcePlay(voice.Source);
            }

            var processedBuf = new uint[1];
            while (true)
            {
                Thread.Sleep(20);
                int processed;
                lock (s_lock)
                {
                    if (!s_ready || !s_voices.ContainsKey(voice.Source)) return;
                    alGetSourcei(voice.Source, AL_BUFFERS_PROCESSED, out processed);
                }

                for (int i = 0; i < processed; i++)
                {
                    lock (s_lock)
                    {
                        if (!s_ready || !s_voices.ContainsKey(voice.Source)) return;
                        alSourceUnqueueBuffers(voice.Source, 1, processedBuf);
                    }
                    if (eof) continue;
                    var pcm = NextChunk();
                    if (pcm.Length == 0) continue;
                    lock (s_lock)
                    {
                        if (!s_ready || !s_voices.ContainsKey(voice.Source)) return;
                        Upload(processedBuf[0], pcm);
                        alSourceQueueBuffers(voice.Source, 1, processedBuf);
                    }
                }

                lock (s_lock)
                {
                    if (!s_ready || !s_voices.ContainsKey(voice.Source)) return;
                    alGetSourcei(voice.Source, AL_SOURCE_STATE, out int state);
                    if (state == AL_PLAYING || state == AL_PAUSED || voice.PauseRequested) continue;
                    alGetSourcei(voice.Source, AL_BUFFERS_QUEUED, out int queued);
                    if (queued > 0) alSourcePlay(voice.Source); // underrun: restart with what is queued
                    else if (eof) { voice.Finished = true; return; }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[AudioBackend] OpenAL streaming of '{Path.GetFileName(path)}' failed: {ex.Message}");
            voice.Finished = true;
            voice.Loading = false;
        }
        finally
        {
            try { decoder?.Dispose(); } catch { }
        }
    }

    static bool TryGetVoiceLocked(uint src, out Voice voice)
    {
        if (s_ready && s_voices.TryGetValue(src, out voice!)) return true;
        voice = null!;
        return false;
    }

    public static bool IsPlaying(uint src)
    {
        lock (s_lock)
        {
            if (!TryGetVoiceLocked(src, out var v) || v.Finished || v.PauseRequested) return false;
            if (v.Loading || v.Streaming) return true;
            alGetSourcei(src, AL_SOURCE_STATE, out int state);
            return state == AL_PLAYING;
        }
    }

    public static bool IsPaused(uint src)
    {
        lock (s_lock)
            return TryGetVoiceLocked(src, out var v) && !v.Finished && v.PauseRequested;
    }

    public static bool IsLoading(uint src)
    {
        lock (s_lock)
            return TryGetVoiceLocked(src, out var v) && !v.Finished && v.Loading;
    }

    public static void SetGain(uint src, float g)
    {
        lock (s_lock)
        {
            if (!TryGetVoiceLocked(src, out _)) return;
            alSourcef(src, AL_GAIN, Math.Clamp(g, 0f, 1f));
        }
    }

    public static void SetPitch(uint src, float pitch)
    {
        lock (s_lock)
        {
            if (!TryGetVoiceLocked(src, out _)) return;
            alSourcef(src, AL_PITCH, Math.Clamp(pitch <= 0f ? 1f : pitch, 0.1f, 3f));
        }
    }

    public static void SetLoop(uint src, bool loop)
    {
        lock (s_lock)
        {
            if (!TryGetVoiceLocked(src, out var v)) return;
            v.Loop = loop;
            // Streams loop by rewinding the decoder; AL_LOOPING would replay the queued buffers.
            if (!v.Streaming && !v.Loading) alSourcei(src, AL_LOOPING, loop ? 1 : 0);
        }
    }

    public static void SetPan(uint src, float pan)
    {
        lock (s_lock)
        {
            if (!TryGetVoiceLocked(src, out _)) return;
            float x = Math.Clamp(pan, -1f, 1f);
            alSource3f(src, AL_POSITION, x, 0f, -MathF.Sqrt(Math.Max(0f, 1f - x * x)));
        }
    }

    public static void Pause(uint src)
    {
        lock (s_lock)
        {
            if (!TryGetVoiceLocked(src, out var v)) return;
            v.PauseRequested = true;
            if (!v.Loading) alSourcePause(src);
        }
    }

    public static void Resume(uint src)
    {
        lock (s_lock)
        {
            if (!TryGetVoiceLocked(src, out var v)) return;
            v.PauseRequested = false;
            if (!v.Loading && !v.Finished) alSourcePlay(src);
        }
    }

    public static void Stop(uint src)
    {
        lock (s_lock)
        {
            if (!s_ready) return;
            if (!s_voices.Remove(src, out var v)) return;
            DeleteVoiceLocked(v);
        }
    }

    static void DeleteVoiceLocked(Voice v)
    {
        uint src = v.Source;
        v.Finished = true;
        alSourceStop(src);
        alSourcei(src, AL_BUFFER, 0); // detaches static and queued buffers before deleting
        alDeleteSources(1, ref src);
        foreach (var b in v.Buffers)
        {
            uint buf = b;
            if (buf != 0) alDeleteBuffers(1, ref buf);
        }
        v.Buffers = Array.Empty<uint>();
    }

    public static void SetListener(System.Numerics.Vector3 pos, System.Numerics.Vector3 fwd, System.Numerics.Vector3 up)
    {
        lock (s_lock)
        {
            if (!s_ready) return;
            alListener3f(AL_POSITION, pos.X, pos.Y, pos.Z);
            float[] ori = { fwd.X, fwd.Y, fwd.Z, up.X, up.Y, up.Z };
            alListenerfv(0x100F, ori);
        }
    }

    const string Lib = "openal";

    [DllImport(Lib)] static extern IntPtr alcOpenDevice(string? name);
    [DllImport(Lib)] static extern IntPtr alcCreateContext(IntPtr device, IntPtr attr);
    [DllImport(Lib)] static extern bool alcMakeContextCurrent(IntPtr ctx);
    [DllImport(Lib)] static extern void alcDestroyContext(IntPtr ctx);
    [DllImport(Lib)] static extern bool alcCloseDevice(IntPtr device);
    [DllImport(Lib)] static extern void alGenBuffers(int n, out uint buffers);
    [DllImport(Lib, EntryPoint = "alGenBuffers")] static extern void alGenBuffersArray(int n, [Out] uint[] buffers);
    [DllImport(Lib)] static extern void alDeleteBuffers(int n, ref uint buffers);
    [DllImport(Lib)] static extern void alGenSources(int n, out uint sources);
    [DllImport(Lib)] static extern void alDeleteSources(int n, ref uint sources);
    [DllImport(Lib)] static extern void alBufferData(uint buffer, int format, IntPtr data, int size, int freq);
    [DllImport(Lib)] static extern void alSourcei(uint source, int param, int value);
    [DllImport(Lib)] static extern void alSourcef(uint source, int param, float value);
    [DllImport(Lib)] static extern void alSource3f(uint source, int param, float x, float y, float z);
    [DllImport(Lib)] static extern void alSourcePlay(uint source);
    [DllImport(Lib)] static extern void alSourcePause(uint source);
    [DllImport(Lib)] static extern void alSourceStop(uint source);
    [DllImport(Lib)] static extern void alSourceQueueBuffers(uint source, int n, uint[] buffers);
    [DllImport(Lib)] static extern void alSourceUnqueueBuffers(uint source, int n, [Out] uint[] buffers);
    [DllImport(Lib)] static extern void alGetSourcei(uint source, int param, out int value);
    [DllImport(Lib)] static extern void alListener3f(int param, float x, float y, float z);
    [DllImport(Lib)] static extern void alListenerfv(int param, float[] values);
}

static class SharedAudioPaths
{
    public static string? Resolve(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        if (Path.IsPathRooted(filePath) && File.Exists(filePath)) return filePath;
        var root = ProjectService.Current?.RootPath;
        if (!string.IsNullOrEmpty(root))
        {
            var c = Path.GetFullPath(Path.Combine(root, filePath));
            if (File.Exists(c)) return c;
            c = Path.GetFullPath(Path.Combine(root, "Assets", filePath));
            if (File.Exists(c)) return c;
            var assets = Path.Combine(root, "Assets");
            if (Directory.Exists(assets))
            {
                try
                {
                    var found = Directory.GetFiles(assets, Path.GetFileName(filePath), SearchOption.AllDirectories);
                    if (found.Length > 0) return found[0];
                }
                catch { }
            }
        }
        return File.Exists(filePath) ? Path.GetFullPath(filePath) : null;
    }
}
#endif
