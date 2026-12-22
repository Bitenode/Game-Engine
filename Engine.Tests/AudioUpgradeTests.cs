using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Game_Engine.Core;
using Game_Engine.Core.Audio;
using Game_Engine.Core.Component;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class AudioUpgradeTests : IDisposable
{
    readonly string _tempDir = Path.Combine(Path.GetTempPath(), "ge_audio_tests_" + Guid.NewGuid().ToString("N"));

    public AudioUpgradeTests()
    {
        Directory.CreateDirectory(_tempDir);
        Time.Reset();
        AudioManager.SetHostPaused(false);
    }

    public void Dispose()
    {
        Time.Reset();
        AudioManager.SetHostPaused(false);
        AudioMixer.ResetToDefaults();
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    // ── Rolloff ──

    [Theory]
    [InlineData(0f)]
    [InlineData(1f)]
    [InlineData(10f)]
    [InlineData(25.5f)]
    [InlineData(50f)]
    [InlineData(80f)]
    public void LinearRolloff_MatchesLegacyFormula(float dist)
    {
        const float min = 1f, max = 50f;
        float legacy = dist <= min ? 1f : 1f - Math.Clamp((dist - min) / Math.Max(max - min, 0.001f), 0f, 1f);
        Assert.Equal(legacy, AudioSpatial.Rolloff(AudioRolloffMode.Linear, dist, min, max), 5);
    }

    [Fact]
    public void LogarithmicRolloff_IsInverseDistanceAndHoldsBeyondMax()
    {
        Assert.Equal(1f, AudioSpatial.Rolloff(AudioRolloffMode.Logarithmic, 0.5f, 2f, 40f), 5);
        Assert.Equal(1f, AudioSpatial.Rolloff(AudioRolloffMode.Logarithmic, 2f, 2f, 40f), 5);
        Assert.Equal(0.5f, AudioSpatial.Rolloff(AudioRolloffMode.Logarithmic, 4f, 2f, 40f), 5);
        Assert.Equal(0.1f, AudioSpatial.Rolloff(AudioRolloffMode.Logarithmic, 20f, 2f, 40f), 5);
        float atMax = AudioSpatial.Rolloff(AudioRolloffMode.Logarithmic, 40f, 2f, 40f);
        Assert.Equal(atMax, AudioSpatial.Rolloff(AudioRolloffMode.Logarithmic, 400f, 2f, 40f), 5);
    }

    [Fact]
    public void CustomRolloff_InterpolatesKeysNormalizedByMaxDistance()
    {
        var curve = AudioRolloffCurve.Parse("0:1, 0.5:0.2, 1:0");
        Assert.Equal(3, curve.KeyCount);
        Assert.Equal(1f, AudioSpatial.Rolloff(AudioRolloffMode.Custom, 0f, 1f, 100f, curve), 5);
        Assert.Equal(0.6f, AudioSpatial.Rolloff(AudioRolloffMode.Custom, 25f, 1f, 100f, curve), 4);
        Assert.Equal(0.2f, AudioSpatial.Rolloff(AudioRolloffMode.Custom, 50f, 1f, 100f, curve), 4);
        Assert.Equal(0f, AudioSpatial.Rolloff(AudioRolloffMode.Custom, 150f, 1f, 100f, curve), 5);
    }

    [Fact]
    public void RolloffCurve_ParsesLooselyAndSortsKeys()
    {
        var curve = AudioRolloffCurve.Parse("1:0; bad, 0:1 0.25:x 0.5:0.5");
        Assert.Equal(3, curve.KeyCount);
        Assert.Equal(0.75f, curve.Evaluate(0.25f), 4);
        Assert.Equal("0:1, 0.5:0.5, 1:0", curve.ToString());

        var empty = AudioRolloffCurve.Parse("");
        Assert.Equal(0, empty.KeyCount);
        Assert.Equal(0.7f, empty.Evaluate(0.3f), 4);
    }

    // ── Pan / spread ──

    [Fact]
    public void Pan_FollowsListenerRightAndScalesWithSpreadAndBlend()
    {
        var listener = SN.Vector3.Zero;
        var right = SN.Vector3.UnitX;
        var onRight = new SN.Vector3(5f, 0f, 0f);

        Assert.Equal(1f, AudioSpatial.Pan(onRight, listener, right, 1f, 0f), 4);
        Assert.Equal(-1f, AudioSpatial.Pan(-onRight, listener, right, 1f, 0f), 4);
        Assert.Equal(0f, AudioSpatial.Pan(new SN.Vector3(0, 0, -5), listener, right, 1f, 0f), 4);
        Assert.Equal(0.5f, AudioSpatial.Pan(onRight, listener, right, 0.5f, 0f), 4);
        Assert.Equal(0.5f, AudioSpatial.Pan(onRight, listener, right, 1f, 90f), 4);
        Assert.Equal(0f, AudioSpatial.Pan(onRight, listener, right, 1f, 180f), 4);
        Assert.Equal(-1f, AudioSpatial.Pan(onRight, listener, right, 1f, 360f), 4);
        Assert.Equal(0f, AudioSpatial.Pan(onRight, listener, right, 0f, 0f), 4);
        Assert.Equal(0f, AudioSpatial.Pan(listener, listener, right, 1f, 0f), 4);
    }

    // ── Doppler ──

    [Fact]
    public void Doppler_StationaryOrDisabledIsUnity()
    {
        var src = new SN.Vector3(0, 0, -10);
        Assert.Equal(1f, AudioSpatial.DopplerPitch(src, SN.Vector3.Zero, SN.Vector3.Zero, SN.Vector3.Zero, 1f), 5);
        Assert.Equal(1f, AudioSpatial.DopplerPitch(src, new SN.Vector3(0, 0, 50), SN.Vector3.Zero, SN.Vector3.Zero, 0f), 5);
        // Moving sideways (perpendicular) does not shift pitch.
        Assert.Equal(1f, AudioSpatial.DopplerPitch(src, new SN.Vector3(30, 0, 0), SN.Vector3.Zero, SN.Vector3.Zero, 1f), 4);
    }

    [Fact]
    public void Doppler_ApproachRaisesAndRecedeLowersPitch()
    {
        const float c = AudioSpatial.SpeedOfSound;
        var src = new SN.Vector3(0, 0, -10);
        var towardListener = new SN.Vector3(0, 0, 34.3f);

        float approach = AudioSpatial.DopplerPitch(src, towardListener, SN.Vector3.Zero, SN.Vector3.Zero, 1f);
        Assert.Equal(c / (c - 34.3f), approach, 4);

        float recede = AudioSpatial.DopplerPitch(src, -towardListener, SN.Vector3.Zero, SN.Vector3.Zero, 1f);
        Assert.Equal(c / (c + 34.3f), recede, 4);

        float listenerMoving = AudioSpatial.DopplerPitch(src, SN.Vector3.Zero, SN.Vector3.Zero, new SN.Vector3(0, 0, -34.3f), 1f);
        Assert.Equal((c + 34.3f) / c, listenerMoving, 4);

        float halfLevel = AudioSpatial.DopplerPitch(src, towardListener, SN.Vector3.Zero, SN.Vector3.Zero, 0.5f);
        Assert.Equal(c / (c - 17.15f), halfLevel, 4);
    }

    [Fact]
    public void Doppler_IsClampedToOneOctave()
    {
        var src = new SN.Vector3(0, 0, -10);
        Assert.Equal(AudioSpatial.MaxDopplerPitch,
            AudioSpatial.DopplerPitch(src, new SN.Vector3(0, 0, 10000f), SN.Vector3.Zero, SN.Vector3.Zero, 5f), 4);
        Assert.Equal(AudioSpatial.MinDopplerPitch,
            AudioSpatial.DopplerPitch(src, new SN.Vector3(0, 0, -10000f), SN.Vector3.Zero, new SN.Vector3(0, 0, 10000f), 5f), 4);
        Assert.Equal(1f, AudioSpatial.DopplerPitch(src, new SN.Vector3(float.NaN, 0, 0), SN.Vector3.Zero, SN.Vector3.Zero, 1f), 5);
    }

    [Fact]
    public void AudioSource_TrackVelocity_SmoothsAndIgnoresTeleports()
    {
        var src = new AudioSource();
        src.TrackVelocity(SN.Vector3.Zero, 0.1f);
        Assert.Equal(SN.Vector3.Zero, src.Velocity);

        src.TrackVelocity(new SN.Vector3(1, 0, 0), 0.1f); // 10 m/s, smoothed halfway
        Assert.Equal(5f, src.Velocity.X, 4);
        src.TrackVelocity(new SN.Vector3(2, 0, 0), 0.1f);
        Assert.Equal(7.5f, src.Velocity.X, 4);

        src.TrackVelocity(new SN.Vector3(1000, 0, 0), 0.1f); // teleport
        Assert.Equal(3.75f, src.Velocity.X, 4);

        src.TrackVelocity(new SN.Vector3(5000, 0, 0), 0f); // frozen frame: no change
        Assert.Equal(3.75f, src.Velocity.X, 4);
    }

    // ── Mixer group cache ──

    [Fact]
    public void MixerGroupLookup_IsCachedAndInvalidatedOnChange()
    {
        AudioMixer.ResetToDefaults();
        var src = new AudioSource { MixerGroup = "Weapons" };

        var first = src.ResolveMixerGroup();
        Assert.NotNull(first);
        Assert.Equal("Weapons", first!.Name);
        for (int i = 0; i < 10; i++)
            Assert.Same(first, src.ResolveMixerGroup());
        Assert.Equal(1, src.MixerLookupCount);

        src.MixerGroup = "Footsteps";
        Assert.Equal("Footsteps", src.ResolveMixerGroup()!.Name);
        Assert.Equal(2, src.MixerLookupCount);

        src.MixerGroup = "";
        src.Channel = AudioChannel.Music;
        Assert.Equal("Music", src.ResolveMixerGroup()!.Name);
        Assert.Equal(3, src.MixerLookupCount);

        AudioMixer.ResetToDefaults();
        var afterReset = src.ResolveMixerGroup();
        Assert.Equal("Music", afterReset!.Name);
        Assert.NotSame(first, afterReset);

        src.MixerGroup = "Boss";
        Assert.Null(src.ResolveMixerGroup());
        AudioMixer.Master.AddChild("Boss");
        Assert.Equal("Boss", src.ResolveMixerGroup()!.Name);
    }

    // ── Pause ──

    [Fact]
    public void GameplayPause_FollowsTimePausedTimeScaleAndHost()
    {
        AudioManager.UpdatePauseState();
        Assert.False(AudioManager.IsGameplayPaused);

        Time.paused = true;
        Assert.True(AudioManager.ShouldPauseGameplay);
        AudioManager.UpdatePauseState();
        Assert.True(AudioManager.IsGameplayPaused);

        Time.paused = false;
        Time.timeScale = 0f;
        AudioManager.UpdatePauseState();
        Assert.True(AudioManager.IsGameplayPaused);

        Time.timeScale = 1f;
        AudioManager.UpdatePauseState();
        Assert.False(AudioManager.IsGameplayPaused);

        AudioManager.SetHostPaused(true);
        Assert.True(AudioManager.IsGameplayPaused);
        AudioManager.SetHostPaused(false);
        Assert.False(AudioManager.IsGameplayPaused);
    }

    // ── Load policy ──

    [Fact]
    public void LoadPolicy_StreamsLargeFilesOnlyInAuto()
    {
        Assert.True(AudioLoadPolicy.ShouldStream(AudioClipLoadMode.Streaming, "a.wav", 10));
        Assert.False(AudioLoadPolicy.ShouldStream(AudioClipLoadMode.DecompressOnLoad, "a.ogg", long.MaxValue));
        Assert.False(AudioLoadPolicy.ShouldStream(AudioClipLoadMode.Auto, "a.ogg", 200 * 1024));
        Assert.True(AudioLoadPolicy.ShouldStream(AudioClipLoadMode.Auto, "music.ogg", 4 * 1024 * 1024));
        Assert.True(AudioLoadPolicy.ShouldStream(AudioClipLoadMode.Auto, "music.MP3", 4 * 1024 * 1024));
        Assert.False(AudioLoadPolicy.ShouldStream(AudioClipLoadMode.Auto, "sfx.wav", 4 * 1024 * 1024));
        Assert.True(AudioLoadPolicy.ShouldStream(AudioClipLoadMode.Auto, "long.wav", 40 * 1024 * 1024));
    }

    // ── Decoding ──

    string WriteRampWav(string name, int frames, int channels = 2, int sampleRate = 44100)
    {
        var pcm = new byte[frames * channels * 2];
        for (int f = 0; f < frames; f++)
            for (int c = 0; c < channels; c++)
            {
                short s = (short)((f % 1000) * 30 * (c == 0 ? 1 : -1));
                int i = (f * channels + c) * 2;
                pcm[i] = (byte)(s & 0xff);
                pcm[i + 1] = (byte)((s >> 8) & 0xff);
            }
        var path = AudioPcmDecoder.WriteTempWav(pcm, sampleRate, channels)!;
        var dest = Path.Combine(_tempDir, name);
        File.Move(path, dest);
        return dest;
    }

    static float RampSample(int frame, int channel) => (frame % 1000) * 30 * (channel == 0 ? 1 : -1) / 32768f;

    [Fact]
    public void Decoders_ReadWavAndConvertToPcm16()
    {
        var path = WriteRampWav("ramp.wav", 2000, channels: 2, sampleRate: 22050);
        using (var dec = AudioDecoders.Open(path))
        {
            Assert.Equal(22050, dec.SampleRate);
            Assert.Equal(2, dec.Channels);
            var all = AudioDecoders.DecodeAll(dec);
            Assert.Equal(4000, all.Length);
            Assert.Equal(RampSample(500, 0), all[1000], 3);
            Assert.Equal(RampSample(500, 1), all[1001], 3);
        }

        Assert.True(AudioPcmDecoder.TryLoadPcm16(path, out var pcm, out int rate, out int ch));
        Assert.Equal(22050, rate);
        Assert.Equal(2, ch);
        Assert.Equal(8000, pcm.Length);

        var mono = AudioPcmDecoder.ToPcm16(new[] { 0.5f, -0.5f, 0f, 1f, 0.25f, 0f }, 3, 1);
        Assert.Equal(4, mono.Length);
        Assert.Equal((short)(0.5f * 32767f), BitConverter.ToInt16(mono, 0));
        Assert.Equal((short)32767, BitConverter.ToInt16(mono, 2));
    }

    [Fact]
    public void Decoders_RejectCorruptOggWithoutThrowingFromPcmLoader()
    {
        var path = Path.Combine(_tempDir, "broken.ogg");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 });
        Assert.ThrowsAny<Exception>(() => { using var d = AudioDecoders.Open(path); AudioDecoders.DecodeAll(d); });
        Assert.False(AudioPcmDecoder.TryLoadPcm16(path, out _, out _, out _));
    }

    [Fact]
    public async Task ClipCache_DecodesOffThreadAndSharesConcurrentLoads()
    {
        var path = WriteRampWav("cache.wav", 4410);
        AudioClipCache.Invalidate(path);

        var a = AudioClipCache.GetOrLoadAsync(path);
        var b = AudioClipCache.GetOrLoadAsync(path);
        var clipA = await a;
        var clipB = await b;
        Assert.NotNull(clipA);
        Assert.Same(clipA, clipB);
        Assert.Equal(4410 * 2, clipA!.Samples.Length);
        Assert.Same(clipA, AudioClipCache.TryGetCached(path));
        Assert.Equal(RampSample(100, 1), clipA.Samples[201], 3);
        AudioClipCache.Invalidate(path);
    }

    [Fact]
    public void PendingVoice_IsSilentUntilClipArrivesThenPlaysFromStart()
    {
        var tcs = new TaskCompletionSource<CachedAudioClip?>();
        var voice = new CachedSoundSampleProvider(tcs.Task, 1f, 1f, false, "SFX");
        var buf = new float[256];
        for (int i = 0; i < buf.Length; i++) buf[i] = 9f;

        Assert.Equal(buf.Length, voice.Read(buf.AsSpan()));
        Assert.All(buf, s => Assert.Equal(0f, s));
        Assert.False(voice.IsReady);
        Assert.True(voice.IsAlive);

        var samples = new float[400];
        for (int i = 0; i < samples.Length; i++) samples[i] = i / 1000f;
        tcs.SetResult(new CachedAudioClip("x.wav", 0, samples, AudioClipCache.MixFormat));

        Assert.True(voice.IsReady);
        Assert.Equal(buf.Length, voice.Read(buf.AsSpan()));
        Assert.Equal(0f, buf[0], 5);
        Assert.Equal(0.001f, buf[1], 5);
        Assert.Equal(0.255f, buf[255], 5);

        Assert.Equal(400 - 256, voice.Read(buf.AsSpan()));
        Assert.False(voice.IsAlive);
    }

    [Fact]
    public void PendingVoice_FailedLoadFinishesVoice()
    {
        var voice = new CachedSoundSampleProvider(Task.FromResult<CachedAudioClip?>(null), 1f, 1f, false, null);
        Assert.False(voice.IsAlive);
        Assert.Equal(0, voice.Read(new float[64].AsSpan()));
    }

    [Fact]
    public void StreamingVoice_PlaysFileThroughRingBufferAndFinishes()
    {
        const int frames = 30000;
        var path = WriteRampWav("stream.wav", frames);
        var voice = new StreamingSoundSampleProvider(path, 1f, 1f, false, null);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!voice.IsReady && DateTime.UtcNow < deadline) Thread.Sleep(5);
        Assert.True(voice.IsReady);
        Thread.Sleep(300); // let the decoder thread fill the ring so reads never underrun

        var collected = new System.Collections.Generic.List<float>();
        var buf = new float[1024];
        while (DateTime.UtcNow < deadline)
        {
            int n = voice.Read(buf.AsSpan());
            if (n == 0) break;
            bool allZero = true;
            for (int i = 0; i < n; i++) if (buf[i] != 0f) { allZero = false; break; }
            if (allZero && collected.Count == 0) { Thread.Sleep(2); continue; }
            for (int i = 0; i < n; i++) collected.Add(buf[i]);
            if (n < buf.Length) break;
        }

        Assert.False(voice.IsAlive);
        Assert.InRange(collected.Count, frames * 2 - 4096, frames * 2 + 4096);
        // Skip the leading silent ramp sample (frame 0 is 0).
        int firstNonZero = collected.FindIndex(s => s != 0f);
        Assert.True(firstNonZero >= 0);
        Assert.Equal(RampSample(1, 0), collected[firstNonZero], 3);
        Assert.Equal(RampSample(1, 1), collected[firstNonZero + 1], 3);
    }

    [Fact]
    public void StreamingVoice_PauseOutputsSilenceAndStopEnds()
    {
        var path = WriteRampWav("pause.wav", 44100);
        var voice = new StreamingSoundSampleProvider(path, 1f, 1f, true, null);
        voice.Pause();
        var buf = new float[512];
        Assert.Equal(buf.Length, voice.Read(buf.AsSpan()));
        Assert.All(buf, s => Assert.Equal(0f, s));
        Assert.True(voice.IsPaused);
        Assert.True(voice.IsAlive);

        voice.Stop();
        Assert.False(voice.IsAlive);
        Assert.Equal(0, voice.Read(buf.AsSpan()));
    }
}
