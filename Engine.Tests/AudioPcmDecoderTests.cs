using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Game_Engine.Core.Audio;
using Xunit;

namespace Engine.Tests;

/// <summary>Decoder-only checks: no audio device is opened.</summary>
public sealed class AudioPcmDecoderTests : IDisposable
{
    private readonly string _tempDir;
    private readonly List<string> _extraFiles = new();

    public AudioPcmDecoderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "EngineAudioPcm_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        foreach (var f in _extraFiles)
        {
            try { if (File.Exists(f)) File.Delete(f); } catch { }
        }
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static byte[] Pcm16(params short[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            bytes[i * 2] = (byte)(samples[i] & 0xff);
            bytes[i * 2 + 1] = (byte)((samples[i] >> 8) & 0xff);
        }
        return bytes;
    }

    private static void WriteWav(string path, short format, short channels, int sampleRate, short bits, byte[] data, bool extraChunk = false)
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        int blockAlign = channels * bits / 8;
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(0);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write(format);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * blockAlign);
        bw.Write((short)blockAlign);
        bw.Write(bits);
        if (extraChunk)
        {
            // Odd-sized chunk exercises the RIFF pad-byte skip.
            bw.Write(Encoding.ASCII.GetBytes("LIST"));
            bw.Write(3);
            bw.Write(new byte[] { 1, 2, 3, 0 });
        }
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(data.Length);
        bw.Write(data);
        bw.Flush();
        fs.Position = 4;
        bw.Write((int)(fs.Length - 8));
    }

    [Fact]
    public void WriteTempWav_ThenTryLoadPcm16_RoundTripsMonoSamplesExactly()
    {
        var pcm = Pcm16(0, 1000, -1000, short.MaxValue, short.MinValue, 42);
        var path = AudioPcmDecoder.WriteTempWav(pcm, 22050, 1);
        Assert.NotNull(path);
        _extraFiles.Add(path!);

        Assert.True(AudioPcmDecoder.TryLoadPcm16(path!, out var loaded, out int rate, out int channels));
        Assert.Equal(22050, rate);
        Assert.Equal(1, channels);
        Assert.Equal(pcm, loaded);
    }

    [Fact]
    public void TryLoadPcm16_StereoWavWithOddSizedExtraChunk_ReadsDataChunk()
    {
        var pcm = Pcm16(100, -100, 200, -200, 300, -300, 400, -400);
        var path = Path.Combine(_tempDir, "stereo.wav");
        WriteWav(path, format: 1, channels: 2, sampleRate: 48000, bits: 16, pcm, extraChunk: true);

        Assert.True(AudioPcmDecoder.TryLoadPcm16(path, out var loaded, out int rate, out int channels));
        Assert.Equal(48000, rate);
        Assert.Equal(2, channels);
        Assert.Equal(pcm, loaded);
    }

    [Fact]
    public void TryLoadPcm16_MissingOrEmptyPath_ReturnsFalse()
    {
        Assert.False(AudioPcmDecoder.TryLoadPcm16("", out var pcm, out _, out _));
        Assert.Empty(pcm);
        Assert.False(AudioPcmDecoder.TryLoadPcm16(Path.Combine(_tempDir, "nope.wav"), out pcm, out _, out _));
        Assert.Empty(pcm);
    }

    [Fact]
    public void TryLoadPcm16_GarbageFile_ReturnsFalseWithoutThrowing()
    {
        var path = Path.Combine(_tempDir, "garbage.wav");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes("this is definitely not a RIFF/WAVE file at all"));

        Assert.False(AudioPcmDecoder.TryLoadPcm16(path, out var pcm, out _, out _));
        Assert.Empty(pcm);
    }

    [Fact]
    public void TryLoadPcm16_EightBitWav_FallsBackToNAudioAndConvertsTo16Bit()
    {
        // PcmWav only accepts 16-bit, so this goes through the NAudio reader path.
        var data = new byte[] { 128, 255, 0, 128, 128, 128, 128, 128 };
        var path = Path.Combine(_tempDir, "eight.wav");
        WriteWav(path, format: 1, channels: 1, sampleRate: 8000, bits: 8, data);

        Assert.True(AudioPcmDecoder.TryLoadPcm16(path, out var pcm, out int rate, out int channels));
        Assert.Equal(8000, rate);
        Assert.Equal(1, channels);
        Assert.Equal(data.Length * 2, pcm.Length);

        short S(int i) => (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));
        Assert.Equal(0, S(0));
        Assert.True(S(1) > 30000, $"expected near-max positive sample, got {S(1)}");
        Assert.True(S(2) < -30000, $"expected near-min negative sample, got {S(2)}");
    }
}
