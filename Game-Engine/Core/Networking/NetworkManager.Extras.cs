#nullable enable
using System;
using System.IO;
using System.Net;
using System.Text;
using Game_Engine.Core.Component;

namespace Game_Engine.Core.Networking
{
    /// <summary>Chat, host-migration roster, relay helpers, security attach.</summary>
    public static partial class NetworkManager
    {
        static NetworkRelayServer? _embeddedRelay;

        /// <summary>Start an embedded <see cref="NetworkRelayServer"/> (NAT assist). Host+1 recommended for the built-in tunnel.</summary>
        public static NetworkRelayServer StartEmbeddedRelay(int port = 7778)
        {
            _embeddedRelay?.Dispose();
            _embeddedRelay = new NetworkRelayServer();
            _embeddedRelay.Start(port);
            return _embeddedRelay;
        }

        public static void StopEmbeddedRelay()
        {
            _embeddedRelay?.Dispose();
            _embeddedRelay = null;
        }

        /// <summary>
        /// Client connect via platform hook (<see cref="NetworkNat.PlatformRelayConnect"/>) or built-in relay tunnel.
        /// </summary>
        public static void StartClientViaRelay(
            string relayHost,
            int relayPort,
            string sessionId,
            string logicalHost = "127.0.0.1",
            int logicalPort = 7777)
        {
            if (IsActive) return;
            if (NetworkNat.PlatformRelayConnect != null && NetworkNat.PlatformRelayConnect(sessionId))
            {
                Log.Info("[NetworkManager] Platform relay connect succeeded.");
                return;
            }

            _transport = new NetworkTransport();
            ApplySecurityToTransport(_transport);
            _transport.OnPeerConnected += OnTransportPeerConnected;
            _transport.OnPeerDisconnected += HandleTransportPeerDisconnected;
            _transport.OnDataReceived += HandleNetworkData;
            _transport.StartClientViaRelay(relayHost, relayPort, sessionId, logicalHost, logicalPort);
            _role = NetworkRole.Client;
            PlanetTerrain.EnsurePlanetNetworkRpcsRegistered();
            Log.Info($"[NetworkManager] Client via relay {relayHost}:{relayPort} session '{sessionId}'.");
        }

        /// <summary>Server: join a relay session so a single remote client can punch through NAT.</summary>
        public static void ServerJoinRelay(string relayHost, int relayPort, string sessionId)
        {
            if (!IsServer || _transport == null) return;
            _transport.JoinRelaySession(relayHost, relayPort, sessionId);
        }

        internal static void ApplySecurityToTransport(NetworkTransport transport)
        {
            NetworkSecurity.AttachTo(transport);
            if (NetworkSecurity.IsConfigured)
            {
                transport.ConnectAuthToken = NetworkSecurity.AuthToken;
                transport.ValidateConnectToken = NetworkSecurity.ValidateConnectToken;
            }
            NetworkServerAdmin.AttachTo(transport);
        }

        /// <summary>Server: disconnect a peer (see <see cref="NetworkServerAdmin.Kick"/>).</summary>
        public static bool KickPeer(int peerId, string reason = "Kicked")
            => NetworkServerAdmin.Kick(peerId, reason);

        /// <summary>Server: ban peer address and disconnect (see <see cref="NetworkServerAdmin.BanAndKick"/>).</summary>
        public static bool BanPeer(int peerId, string reason = "Banned")
            => NetworkServerAdmin.BanAndKick(peerId, reason);

        /// <summary>Max client peers (0 = unlimited). Prefer setting before <see cref="StartServer"/>.</summary>
        public static int MaxPlayers
        {
            get => NetworkServerAdmin.MaxPlayers;
            set
            {
                NetworkServerAdmin.MaxPlayers = Math.Max(0, value);
                if (_transport != null)
                    _transport.MaxPlayers = NetworkServerAdmin.MaxPlayers;
            }
        }

        /// <summary>Server: broadcast peer id + endpoint roster for host migration.</summary>
        public static void ServerBroadcastHostRoster()
        {
            if (!IsServer || _transport == null || !NetworkHostMigration.Enabled) return;

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write((byte)NetMessageType.HostMigration);

            // Include server as peer 0 with listen port; clients with their remote endpoints.
            var entries = new System.Collections.Generic.List<(int id, string addr, int port)>();
            entries.Add((0, GuessLocalAddress(), _transport.LocalPort));
            foreach (var peer in _transport.Peers.Values)
            {
                if (peer.PeerId == 0 || peer.State != ConnectionState.Connected) continue;
                var ep = peer.EndPoint;
                entries.Add((peer.PeerId, ep.Address.ToString(), ep.Port));
            }

            bw.Write(entries.Count);
            foreach (var e in entries)
            {
                bw.Write(e.id);
                bw.Write(e.addr);
                bw.Write(e.port);
            }
            _transport.SendToAll(ms.ToArray(), 1, DeliveryMode.ReliableOrdered);
        }

        static string GuessLocalAddress()
        {
            try
            {
                using var socket = new System.Net.Sockets.Socket(
                    System.Net.Sockets.AddressFamily.InterNetwork,
                    System.Net.Sockets.SocketType.Dgram,
                    System.Net.Sockets.ProtocolType.Udp);
                socket.Connect("8.8.8.8", 65530);
                if (socket.LocalEndPoint is IPEndPoint ep)
                    return ep.Address.ToString();
            }
            catch { /* ignore */ }
            return "127.0.0.1";
        }

        internal static bool SendChatPacket(string message)
        {
            if (_transport == null) return false;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write((byte)NetMessageType.Chat);
            bw.Write(message);
            var bytes = ms.ToArray();

            if (IsServer)
            {
                _transport.SendToAll(bytes, 1, DeliveryMode.ReliableOrdered);
                NetworkChat.Raise(LocalPeerId, message);
                return true;
            }

            if (IsClient)
            {
                _transport.Send(0, bytes, 1, DeliveryMode.ReliableOrdered);
                return true;
            }
            return false;
        }

        static void HandleChatMessage(int peerId, BinaryReader br)
        {
            try
            {
                string msg = br.ReadString();
                if (msg.Length > NetworkChat.MaxMessageChars)
                    msg = msg[..NetworkChat.MaxMessageChars];

                if (IsServer)
                {
                    using var ms = new MemoryStream();
                    using var bw = new BinaryWriter(ms, Encoding.UTF8);
                    bw.Write((byte)NetMessageType.Chat);
                    bw.Write(msg);
                    _transport?.SendToAll(ms.ToArray(), 1, DeliveryMode.ReliableOrdered);
                    NetworkChat.Raise(peerId, msg);
                }
                else if (IsClient)
                    NetworkChat.Raise(peerId, msg);
            }
            catch (Exception ex)
            {
                Log.Warning($"[NetworkChat] {ex.Message}");
            }
        }

        static void HandleHostMigrationMessage(BinaryReader br)
        {
            if (IsClient)
                NetworkHostMigration.ApplyRoster(br);
        }

        static void HandleInterestMessage(BinaryReader br)
        {
            NetworkInterest.HandleInterestWire(br);
        }
    }
}
