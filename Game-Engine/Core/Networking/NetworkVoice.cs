#nullable enable
using System;

namespace Game_Engine.Core.Networking
{
    /// <summary>
    /// Voice chat is not implemented in core. Hook a platform audio SDK (Steam Voice, Vivox, WebRTC)
    /// and optionally push opaque frames through <see cref="NetworkManager.SendClientInputToServer"/> or a custom RPC.
    /// </summary>
    public static class NetworkVoice
    {
        /// <summary>Always false — core does not capture or mix microphone audio.</summary>
        public static bool IsSupported => false;

        /// <summary>Raised only if a future/core-adjacent implementation delivers PCM frames.</summary>
        public static event Action<int /*peerId*/, byte[] /*pcm*/>? OnVoiceFrame;

        public static bool StartCapture()
        {
            Log.Warning("[NetworkVoice] Not supported in core — use a platform voice SDK.");
            return false;
        }

        public static void StopCapture() { }

        /// <summary>No-op stub so game code can call a stable API.</summary>
        public static void SendFrame(byte[] pcmFrame)
        {
            _ = pcmFrame;
            OnVoiceFrame?.Invoke(NetworkManager.LocalPeerId, Array.Empty<byte>());
        }
    }
}
