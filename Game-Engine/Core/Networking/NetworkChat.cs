#nullable enable
using System;
using System.IO;
using System.Text;

namespace Game_Engine.Core.Networking
{
    /// <summary>Text chat over the reliable channel. Voice is not implemented in core (use a platform audio SDK).</summary>
    public static class NetworkChat
    {
        public const int MaxMessageChars = 256;

        /// <summary>Raised when a chat message is accepted (server local + all clients after broadcast).</summary>
        public static event Action<int /*fromPeerId*/, string /*message*/>? OnMessage;

        /// <summary>Send a chat line. Server broadcasts; clients send to server for rebroadcast.</summary>
        public static bool Send(string message)
        {
            if (!NetworkManager.IsActive || string.IsNullOrWhiteSpace(message))
                return false;
            message = message.Trim();
            if (message.Length > MaxMessageChars)
                message = message[..MaxMessageChars];

            return NetworkManager.SendChatPacket(message);
        }

        internal static void Raise(int fromPeerId, string message)
            => OnMessage?.Invoke(fromPeerId, message);
    }
}
