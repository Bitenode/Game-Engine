#nullable enable
using System;
using System.IO;

namespace Game_Engine.Core
{
    /// <summary>Minimal 16-bit PCM WAV reader shared by OpenAL and the cross-platform decoder.</summary>
    internal static class PcmWav
    {
        public static bool TryLoad(string path, out byte[] pcm, out int sampleRate, out int channels)
        {
            pcm = Array.Empty<byte>();
            sampleRate = 44100;
            channels = 2;
            try
            {
                using var fs = File.OpenRead(path);
                using var br = new BinaryReader(fs);
                if (new string(br.ReadChars(4)) != "RIFF") return false;
                br.ReadInt32();
                if (new string(br.ReadChars(4)) != "WAVE") return false;

                short bits = 16;
                while (fs.Position + 8 <= fs.Length)
                {
                    var id = new string(br.ReadChars(4));
                    int size = br.ReadInt32();
                    long next = fs.Position + size;
                    if (id == "fmt ")
                    {
                        short fmt = br.ReadInt16();
                        channels = br.ReadInt16();
                        sampleRate = br.ReadInt32();
                        br.ReadInt32();
                        br.ReadInt16();
                        bits = br.ReadInt16();
                        if (fmt != 1 || bits != 16) return false;
                    }
                    else if (id == "data")
                    {
                        pcm = br.ReadBytes(size);
                        return pcm.Length > 0;
                    }
                    fs.Position = next + (size & 1);
                }
            }
            catch { }
            return false;
        }
    }
}
