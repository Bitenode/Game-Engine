#nullable enable
using System;
using System.Security.Cryptography;
using System.Text;

namespace Game_Engine.Core.Networking
{
    /// <summary>
    /// Shared-secret session auth and optional AES payload encryption for the UDP transport.
    /// Set <see cref="SharedSecret"/> before <see cref="NetworkManager.StartServer"/> / <see cref="NetworkManager.StartClient"/>.
    /// Not a substitute for TLS or a full identity platform — suitable for private internet / LAN games.
    /// </summary>
    public static class NetworkSecurity
    {
        static string? _sharedSecret;
        static byte[]? _key;
        static byte[]? _authToken;
        static bool _encryptPayloads = true;

        /// <summary>Shared passphrase (trimmed). Empty/null disables auth and encryption hooks.</summary>
        public static string? SharedSecret
        {
            get => _sharedSecret;
            set
            {
                _sharedSecret = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                Derive();
            }
        }

        /// <summary>When a secret is set, encrypt application DATA payloads (default true).</summary>
        public static bool EncryptPayloads
        {
            get => _encryptPayloads;
            set => _encryptPayloads = value;
        }

        /// <summary>True when a secret is configured.</summary>
        public static bool IsConfigured => _key != null && _key.Length > 0;

        /// <summary>16-byte auth token derived from the secret (sent with CONNECT).</summary>
        public static byte[]? AuthToken => _authToken;

        public static void Clear()
        {
            _sharedSecret = null;
            _key = null;
            _authToken = null;
        }

        static void Derive()
        {
            if (_sharedSecret == null)
            {
                _key = null;
                _authToken = null;
                return;
            }

            using var sha = SHA256.Create();
            _key = sha.ComputeHash(Encoding.UTF8.GetBytes("GE_NET_KEY|" + _sharedSecret));
            _authToken = sha.ComputeHash(Encoding.UTF8.GetBytes("GE_NET_AUTH|" + _sharedSecret));
            // Use first 16 bytes as connect token
            Array.Resize(ref _authToken, 16);
        }

        /// <summary>Validate a connect token from a client. When no secret is set, always succeeds.</summary>
        public static bool ValidateConnectToken(ReadOnlySpan<byte> token)
        {
            if (!IsConfigured || _authToken == null) return true;
            if (token.Length < 16) return false;
            return CryptographicOperations.FixedTimeEquals(token[..16], _authToken);
        }

        public static byte[]? Encrypt(byte[] plaintext)
        {
            if (!_encryptPayloads || _key == null || plaintext == null || plaintext.Length == 0)
                return plaintext;

            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] cipher = new byte[plaintext.Length];
            byte[] tag = new byte[16];
            using var aes = new AesGcm(_key, 16);
            aes.Encrypt(nonce, plaintext, cipher, tag);

            var result = new byte[12 + 16 + cipher.Length];
            nonce.CopyTo(result, 0);
            tag.CopyTo(result, 12);
            cipher.CopyTo(result, 28);
            return result;
        }

        public static byte[]? Decrypt(byte[] blob)
        {
            if (!_encryptPayloads || _key == null || blob == null)
                return blob;
            if (blob.Length < 28) return null;

            var nonce = blob.AsSpan(0, 12);
            var tag = blob.AsSpan(12, 16);
            var cipher = blob.AsSpan(28);
            var plain = new byte[cipher.Length];
            try
            {
                using var aes = new AesGcm(_key, 16);
                aes.Decrypt(nonce, cipher, tag, plain);
                return plain;
            }
            catch (CryptographicException)
            {
                return null;
            }
        }

        /// <summary>Install encrypt/decrypt hooks on a transport instance.</summary>
        public static void AttachTo(NetworkTransport transport)
        {
            if (transport == null) return;
            if (!IsConfigured)
            {
                transport.EncryptOutbound = null;
                transport.DecryptInbound = null;
                return;
            }

            transport.EncryptOutbound = Encrypt;
            transport.DecryptInbound = Decrypt;
        }
    }
}
