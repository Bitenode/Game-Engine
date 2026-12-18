#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Game_Engine.Core.Networking
{
    /// <summary>Connection state for a network peer.</summary>
    public enum ConnectionState
    {
        Disconnected,
        Connecting,
        Connected,
        Disconnecting
    }

    /// <summary>Network delivery mode for messages.</summary>
    public enum DeliveryMode
    {
        Unreliable,         // UDP fire-and-forget (position updates)
        ReliableOrdered,    // TCP-like reliable and ordered (RPCs, state changes)
        ReliableUnordered   // Reliable but may arrive out of order
    }

    /// <summary>
    /// Represents a connected network peer (client or server-side client connection).
    /// </summary>
    public sealed class NetworkPeer
    {
        public int PeerId { get; internal set; }
        public IPEndPoint EndPoint { get; internal set; } = null!;
        public ConnectionState State { get; internal set; } = ConnectionState.Disconnected;
        public double Latency { get; internal set; }
        public DateTime ConnectedAt { get; internal set; }

        /// <summary>UTC time of the last inbound packet from this peer (keepalive / timeout).</summary>
        public DateTime LastHeardUtc { get; internal set; }

        /// <summary>UTC time of the last outbound ping sent to this peer (for RTT measurement).</summary>
        internal DateTime? LastPingSentUtc { get; set; }

        /// <summary>User-assigned data for this peer (e.g., player name).</summary>
        public object? UserData { get; set; }
    }

    /// <summary>
    /// A network message received from a peer.
    /// </summary>
    public readonly struct NetworkMessage
    {
        public readonly int PeerId;
        public readonly byte Channel;
        public readonly byte[] Data;
        public readonly DeliveryMode Delivery;

        public NetworkMessage(int peerId, byte channel, byte[] data, DeliveryMode delivery)
        {
            PeerId = peerId;
            Channel = channel;
            Data = data;
            Delivery = delivery;
        }
    }

    /// <summary>
    /// Low-level UDP network transport.
    /// Provides reliable and unreliable message delivery over UDP.
    /// Handles connection management, keepalives, and basic flow control.
    /// </summary>
    public sealed class NetworkTransport : IDisposable
    {
        // ── Events ──
        public event Action<NetworkPeer>? OnPeerConnected;
        public event Action<NetworkPeer, string>? OnPeerDisconnected;
        public event Action<NetworkPeer, byte[], byte>? OnDataReceived;

        // ── State ──
        private UdpClient? _udp;
        private readonly Dictionary<int, NetworkPeer> _peers = new();
        private readonly Queue<NetworkMessage> _incomingQueue = new();
        private readonly object _lock = new();
        private Thread? _receiveThread;
        private bool _running;
        private int _nextPeerId = 1;
        private bool _isServer;
        private int _localPort;
        private DateTime _lastServerWidePingUtc;

        /// <summary>Remove peers that send nothing for this long (client crash, closed app, lost route).</summary>
        const double PeerIdleTimeoutSeconds = 12.0;

        /// <summary>Server sends <see cref="MSG_PING"/> this often so idle clients still refresh <see cref="NetworkPeer.LastHeardUtc"/>.</summary>
        const double ServerPingIntervalSeconds = 3.0;

        /// <summary>Client gives up waiting for <see cref="MSG_CONNECT_ACK"/>.</summary>
        const double ClientConnectTimeoutSeconds = 10.0;

        /// <summary>Interval before retransmitting an unacknowledged reliable packet.</summary>
        const double RetryIntervalMs = 200.0;

        /// <summary>Maximum retransmission attempts before dropping an unacknowledged reliable packet.</summary>
        const int MaxRetryAttempts = 5;

        /// <summary>High bit used on the wire to keep ReliableUnordered sequence numbers disjoint from ReliableOrdered.</summary>
        const uint UnorderedSeqFlag = 0x8000_0000u;

        /// <summary>Maximum buffered out-of-order packets per peer for ReliableOrdered delivery.</summary>
        const int MaxReorderBuffer = 256;

        /// <summary>Maximum remembered sequence numbers per peer for ReliableUnordered deduplication.</summary>
        const int MaxRecentUnordered = 256;

        /// <summary>Header size of a MSG_DATA packet: type(1) + channel(1) + delivery(1) + seq(4) + length(4).</summary>
        public const int DataPacketHeaderSize = 11;

        private readonly struct PendingAck
        {
            public readonly IPEndPoint Target;
            public readonly int PeerId;
            public readonly byte[] Data;
            public readonly DateTime SentTimeUtc;
            public readonly int Retries;

            public PendingAck(IPEndPoint target, int peerId, byte[] data, DateTime sentTimeUtc, int retries)
            {
                Target = target;
                PeerId = peerId;
                Data = data;
                SentTimeUtc = sentTimeUtc;
                Retries = retries;
            }
        }

        private sealed class PeerReliabilityState
        {
            public uint NextOrderedSeq;
            public uint NextUnorderedSeq;
            public uint ExpectedOrderedSeq;
            public readonly SortedDictionary<uint, NetworkMessage> OrderedBuffer = new();
            public readonly HashSet<uint> RecentUnorderedSet = new();
            public readonly Queue<uint> RecentUnorderedOrder = new();
        }

        // ── Reliability ──
        private readonly Dictionary<(int peerId, uint seq), PendingAck> _pendingAcks = new();
        private readonly Dictionary<int, PeerReliabilityState> _peerReliability = new();

        // ── Protocol constants ──
        private const byte MSG_CONNECT = 0x01;
        private const byte MSG_CONNECT_ACK = 0x02;
        private const byte MSG_DATA = 0x03;
        private const byte MSG_ACK = 0x04;
        private const byte MSG_DISCONNECT = 0x05;
        private const byte MSG_PING = 0x06;
        private const byte MSG_PONG = 0x07;

        /// <summary>All connected peers.</summary>
        public IReadOnlyDictionary<int, NetworkPeer> Peers => _peers;

        /// <summary>Is this transport running as a server?</summary>
        public bool IsServer => _isServer;

        /// <summary>Is the transport currently active?</summary>
        public bool IsRunning => _running;

        /// <summary>Local port number.</summary>
        public int LocalPort => _localPort;

        /// <summary>Server is 0. Clients receive an assigned id in the connect ack.</summary>
        public int LocalPeerId { get; private set; } = -1;

        /// <summary>
        /// Development-only: probability in [0,1] that an inbound payload is dropped before delivery (stress testing).
        /// Does not simulate latency; use for lossy-link testing on loopback.
        /// </summary>
        public double SimulatedIncomingPacketLossChance { get; set; }

        /// <summary>Optional encrypt hook applied to application payloads before packing MSG_DATA (see <see cref="NetworkSecurity"/>).</summary>
        public Func<byte[], byte[]?>? EncryptOutbound { get; set; }

        /// <summary>Optional decrypt hook applied after unpacking MSG_DATA. Return null to drop.</summary>
        public Func<byte[], byte[]?>? DecryptInbound { get; set; }

        /// <summary>Optional connect auth token (16 bytes) appended to MSG_CONNECT when set.</summary>
        public byte[]? ConnectAuthToken { get; set; }

        /// <summary>When set on the server, validates inbound CONNECT tokens.</summary>
        public Func<ReadOnlySpan<byte>, bool>? ValidateConnectToken { get; set; }

        /// <summary>
        /// Server: max simultaneous client peers (0 = unlimited). Does not count the listen peer itself.
        /// </summary>
        public int MaxPlayers { get; set; }

        /// <summary>Server: when set, return true to reject CONNECT from this endpoint (ban / allow-list).</summary>
        public Func<IPEndPoint, bool>? ShouldRejectConnect { get; set; }

        // ── Optional UDP relay tunnel (NAT assist) ──
        IPEndPoint? _relayEndPoint;
        string? _relaySession;
        const byte RelayMsgJoin = 1;
        const byte RelayMsgJoined = 2;
        const byte RelayMsgForward = 3;

        /// <summary>
        /// Start as a server, listening on the specified port.
        /// </summary>
        public void StartServer(int port)
        {
            if (_running) return;
            _isServer = true;
            LocalPeerId = 0;
            _localPort = port;
            _udp = new UdpClient(port);
            _lastServerWidePingUtc = DateTime.UtcNow;
            StartReceiveThread();
            Log.Info($"[Network] Server started on port {port}.");
        }

        /// <summary>
        /// Start as a client and connect to a server.
        /// </summary>
        public void StartClient(string host, int port)
            => StartClientCore(host, port, relayHost: null, relayPort: 0, relaySession: null);

        /// <summary>
        /// Connect through a <see cref="NetworkRelayServer"/> session (both peers must use the same session id).
        /// Game packets are forwarded by the relay; <paramref name="host"/>/<paramref name="port"/> identify the logical server for peer 0 bookkeeping.
        /// </summary>
        public void StartClientViaRelay(string relayHost, int relayPort, string sessionId, string logicalHost = "0.0.0.0", int logicalPort = 7777)
            => StartClientCore(logicalHost, logicalPort, relayHost, relayPort, sessionId);

        void StartClientCore(string host, int port, string? relayHost, int relayPort, string? relaySession)
        {
            if (_running) return;
            _isServer = false;
            _udp = new UdpClient(0); // Bind to any available port
            _localPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

            IPAddress addr;
            if (!IPAddress.TryParse(host, out addr!))
                addr = IPAddress.Loopback;
            var serverEP = NormalizeEndPoint(new IPEndPoint(addr, port));
            var peer = new NetworkPeer
            {
                PeerId = 0, // Server is always peer 0 for clients
                EndPoint = serverEP,
                State = ConnectionState.Connecting,
                ConnectedAt = DateTime.UtcNow,
                LastHeardUtc = DateTime.UtcNow
            };
            _peers[0] = peer;

            if (!string.IsNullOrWhiteSpace(relayHost) && !string.IsNullOrWhiteSpace(relaySession) && relayPort > 0)
            {
                if (!IPAddress.TryParse(relayHost, out var relayAddr))
                    relayAddr = Dns.GetHostAddresses(relayHost)[0];
                _relayEndPoint = NormalizeEndPoint(new IPEndPoint(relayAddr, relayPort));
                _relaySession = relaySession.Trim();
            }

            StartReceiveThread();

            if (_relayEndPoint != null && _relaySession != null)
            {
                using var jms = new MemoryStream();
                using var jbw = new BinaryWriter(jms, Encoding.UTF8);
                jbw.Write(RelayMsgJoin);
                jbw.Write(_relaySession);
                SendRawDirect(_relayEndPoint, jms.ToArray());
            }

            // Send connection request (optional 16-byte auth token)
            byte[] connectPkt;
            if (ConnectAuthToken != null && ConnectAuthToken.Length >= 16)
            {
                connectPkt = new byte[1 + 16];
                connectPkt[0] = MSG_CONNECT;
                Buffer.BlockCopy(ConnectAuthToken, 0, connectPkt, 1, 16);
            }
            else
                connectPkt = new[] { MSG_CONNECT };

            SendRaw(serverEP, connectPkt);
            Log.Info(_relayEndPoint != null
                ? $"[Network] Client connecting via relay {_relayEndPoint} session '{_relaySession}'..."
                : $"[Network] Client connecting to {host}:{port}...");
        }

        /// <summary>Server: also join a relay session so clients can reach this host through NAT.</summary>
        public void JoinRelaySession(string relayHost, int relayPort, string sessionId)
        {
            if (_udp == null || string.IsNullOrWhiteSpace(sessionId)) return;
            if (!IPAddress.TryParse(relayHost, out var relayAddr))
                relayAddr = Dns.GetHostAddresses(relayHost)[0];
            _relayEndPoint = NormalizeEndPoint(new IPEndPoint(relayAddr, relayPort));
            _relaySession = sessionId.Trim();
            using var jms = new MemoryStream();
            using var jbw = new BinaryWriter(jms, Encoding.UTF8);
            jbw.Write(RelayMsgJoin);
            jbw.Write(_relaySession);
            SendRawDirect(_relayEndPoint, jms.ToArray());
            Log.Info($"[Network] Server joined relay {_relayEndPoint} session '{_relaySession}'.");
        }

        /// <summary>
        /// Build a wire-format MSG_DATA packet.
        /// </summary>
        public static byte[] BuildDataPacket(byte channel, DeliveryMode delivery, uint seq, byte[] data)
        {
            var payload = data ?? Array.Empty<byte>();
            using var ms = new MemoryStream(DataPacketHeaderSize + payload.Length);
            using var bw = new BinaryWriter(ms);

            bw.Write(MSG_DATA);
            bw.Write(channel);
            bw.Write((byte)delivery);
            bw.Write(seq);
            bw.Write(payload.Length);
            bw.Write(payload);
            return ms.ToArray();
        }

        /// <summary>
        /// Parse and bounds-check a wire-format MSG_DATA packet.
        /// Returns false without throwing if the packet is truncated, has a negative or out-of-bounds length,
        /// or carries an invalid delivery mode.
        /// </summary>
        public static bool TryParseDataPacket(
            byte[]? data,
            out byte channel,
            out DeliveryMode delivery,
            out uint seq,
            out byte[] payload)
        {
            channel = 0;
            delivery = DeliveryMode.Unreliable;
            seq = 0;
            payload = Array.Empty<byte>();

            if (data == null || data.Length < DataPacketHeaderSize || data[0] != MSG_DATA)
                return false;

            channel = data[1];
            byte rawDelivery = data[2];
            if (rawDelivery > (byte)DeliveryMode.ReliableUnordered)
                return false;

            delivery = (DeliveryMode)rawDelivery;
            seq = BitConverter.ToUInt32(data, 3);
            int len = BitConverter.ToInt32(data, 7);

            int remaining = data.Length - DataPacketHeaderSize;
            if (len < 0 || len > remaining)
                return false;

            if (len > 0)
            {
                payload = new byte[len];
                Buffer.BlockCopy(data, DataPacketHeaderSize, payload, 0, len);
            }

            return true;
        }

        /// <summary>
        /// Send data to a specific peer.
        /// </summary>
        public void Send(int peerId, byte[] data, byte channel = 0, DeliveryMode delivery = DeliveryMode.ReliableOrdered)
        {
            if (!_peers.TryGetValue(peerId, out var peer) || peer.State != ConnectionState.Connected)
                return;

            byte[] payload = data ?? Array.Empty<byte>();
            if (EncryptOutbound != null)
            {
                var enc = EncryptOutbound(payload);
                if (enc == null) return;
                payload = enc;
            }

            uint seq;
            lock (_lock)
            {
                var rel = GetOrCreateReliabilityState(peerId);
                seq = delivery switch
                {
                    DeliveryMode.ReliableOrdered => rel.NextOrderedSeq++,
                    DeliveryMode.ReliableUnordered => UnorderedSeqFlag | (rel.NextUnorderedSeq++ & ~UnorderedSeqFlag),
                    _ => 0u
                };
            }

            var packet = BuildDataPacket(channel, delivery, seq, payload);

            if (delivery != DeliveryMode.Unreliable)
            {
                lock (_pendingAcks)
                    _pendingAcks[(peerId, seq)] = new PendingAck(peer.EndPoint, peerId, packet, DateTime.UtcNow, 0);
            }

            SendRaw(peer.EndPoint, packet);
        }

        /// <summary>
        /// Send data to all connected peers.
        /// </summary>
        public void SendToAll(byte[] data, byte channel = 0, DeliveryMode delivery = DeliveryMode.ReliableOrdered)
        {
            foreach (var peer in _peers.Values)
            {
                if (peer.State == ConnectionState.Connected)
                    Send(peer.PeerId, data, channel, delivery);
            }
        }

        /// <summary>
        /// Process incoming messages. Call each frame from the game loop.
        /// Returns queued messages and fires events.
        /// </summary>
        public void Poll()
        {
            List<NetworkMessage>? batch = null;
            lock (_lock)
            {
                if (_incomingQueue.Count > 0)
                {
                    batch = new List<NetworkMessage>(_incomingQueue.Count);
                    while (_incomingQueue.Count > 0)
                        batch.Add(_incomingQueue.Dequeue());
                }
            }

            if (batch != null)
            {
                foreach (var msg in batch)
                {
                    if (_peers.TryGetValue(msg.PeerId, out var peer))
                        OnDataReceived?.Invoke(peer, msg.Data, msg.Channel);
                }
            }

            // Retry unacknowledged reliable messages
            RetryPending();
            UpdateTimeoutsAndKeepalive();
        }

        /// <summary>
        /// Disconnect a specific peer.
        /// </summary>
        public void Disconnect(int peerId)
        {
            if (_peers.TryGetValue(peerId, out var peer))
            {
                SendRaw(peer.EndPoint, new[] { MSG_DISCONNECT });
                peer.State = ConnectionState.Disconnected;
                _peers.Remove(peerId);
                ClearPeerReliability(peerId);
                OnPeerDisconnected?.Invoke(peer, "Disconnected");
            }
        }

        /// <summary>
        /// Shut down the transport and disconnect all peers.
        /// </summary>
        public void Dispose()
        {
            _running = false;

            foreach (var peer in _peers.Values)
            {
                try { SendRaw(peer.EndPoint, new[] { MSG_DISCONNECT }); } catch { }
            }

            _peers.Clear();
            lock (_lock) _peerReliability.Clear();
            lock (_pendingAcks) _pendingAcks.Clear();
            _udp?.Close();
            _udp?.Dispose();
            _udp = null;
            _receiveThread?.Join(1000);
            Log.Info("[Network] Transport shut down.");
        }

        // ── Internal ──

        private void StartReceiveThread()
        {
            _running = true;
            _receiveThread = new Thread(ReceiveLoop)
            {
                IsBackground = true,
                Name = "NetworkReceive"
            };
            _receiveThread.Start();
        }

        private void ReceiveLoop()
        {
            while (_running && _udp != null)
            {
                try
                {
                    var ep = new IPEndPoint(IPAddress.Any, 0);
                    var data = _udp.Receive(ref ep);
                    if (data.Length == 0) continue;

                    ProcessPacket(data, ep);
                }
                catch (SocketException) when (!_running) { break; }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex)
                {
                    Log.Warning($"[Network] Receive error: {ex.Message}");
                }
            }
        }

        private void ProcessPacket(byte[] data, IPEndPoint from)
        {
            // Unwrap relay forward frames (payload is the original game datagram).
            // Only when tunneled — RelayMsg* values collide with MSG_CONNECT_ACK / MSG_DATA.
            if (_relayEndPoint != null && data.Length > 1)
            {
                if (data[0] == RelayMsgJoined)
                    return;
                if (data[0] == RelayMsgForward)
                {
                    try
                    {
                        using var ms = new MemoryStream(data, 1, data.Length - 1);
                        using var br = new BinaryReader(ms, Encoding.UTF8);
                        br.ReadString(); // session
                        int len = br.ReadInt32();
                        if (len < 1 || len > 64 * 1024) return;
                        data = br.ReadBytes(len);
                        from = _peers.TryGetValue(0, out var serverPeer) ? serverPeer.EndPoint : from;
                    }
                    catch { return; }
                }
            }

            byte type = data[0];

            // Refresh last-seen for any packet except a brand-new server-side connect handshake.
            if (!(type == MSG_CONNECT && _isServer))
                TouchPeerByEndPoint(from);

            switch (type)
            {
                case MSG_CONNECT:
                    HandleConnect(from, data);
                    break;

                case MSG_CONNECT_ACK:
                    HandleConnectAck(from, data);
                    break;

                case MSG_DATA:
                    HandleData(from, data);
                    break;

                case MSG_ACK:
                    HandleAck(from, data);
                    break;

                case MSG_DISCONNECT:
                    HandleDisconnect(from);
                    break;

                case MSG_PING:
                    HandlePing(from, data);
                    break;

                case MSG_PONG:
                    HandlePong(from, data);
                    break;
            }
        }

        private void HandleConnect(IPEndPoint from, byte[] data)
        {
            if (!_isServer) return;

            if (ValidateConnectToken != null)
            {
                ReadOnlySpan<byte> token = data.Length >= 17 ? data.AsSpan(1, 16) : ReadOnlySpan<byte>.Empty;
                if (!ValidateConnectToken(token))
                {
                    Log.Warning($"[Network] Rejected CONNECT from {from} (auth token).");
                    return;
                }
            }

            var ep = NormalizeEndPoint(from);
            if (ShouldRejectConnect != null && ShouldRejectConnect(ep))
            {
                Log.Warning($"[Network] Rejected CONNECT from {from} (policy).");
                return;
            }

            if (MaxPlayers > 0)
            {
                int connected = 0;
                foreach (var p in _peers.Values)
                {
                    if (p.State == ConnectionState.Connected)
                        connected++;
                }
                if (connected >= MaxPlayers)
                {
                    Log.Warning($"[Network] Rejected CONNECT from {from} (server full, {MaxPlayers} max).");
                    return;
                }
            }

            int peerId = _nextPeerId++;
            var peer = new NetworkPeer
            {
                PeerId = peerId,
                EndPoint = ep,
                State = ConnectionState.Connected,
                ConnectedAt = DateTime.UtcNow,
                LastHeardUtc = DateTime.UtcNow
            };
            _peers[peerId] = peer;

            // Send connect ack with assigned peer ID
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write(MSG_CONNECT_ACK);
            bw.Write(peerId);
            SendRaw(from, ms.ToArray());

            OnPeerConnected?.Invoke(peer);
            Log.Info($"[Network] Peer {peerId} connected from {from}.");
        }

        private void HandleConnectAck(IPEndPoint from, byte[] data)
        {
            if (_isServer || data.Length < 5) return;

            using var ms = new MemoryStream(data, 1, data.Length - 1);
            using var br = new BinaryReader(ms);
            int assignedId = br.ReadInt32();

            if (_peers.TryGetValue(0, out var peer))
            {
                peer.State = ConnectionState.Connected;
                peer.LastHeardUtc = DateTime.UtcNow;
                LocalPeerId = assignedId;
                Log.Info($"[Network] Connected to server (assigned peer ID: {assignedId}).");
                OnPeerConnected?.Invoke(peer);
            }
        }

        private void HandleData(IPEndPoint from, byte[] data)
        {
            if (!TryParseDataPacket(data, out byte channel, out var delivery, out uint seq, out var payload))
            {
                Log.Warning($"[Network] Rejected malformed DATA packet from {from} ({data?.Length ?? 0} bytes).");
                return;
            }

            if (SimulatedIncomingPacketLossChance > 0 &&
                SimulatedIncomingPacketLossChance < 1.0 &&
                System.Random.Shared.NextDouble() < SimulatedIncomingPacketLossChance)
                return;

            // Find peer
            int peerId = FindPeerByEndPoint(from);
            if (peerId < 0) return;

            // Always send ack for reliable messages (including duplicates whose previous ack may have been lost).
            if (delivery != DeliveryMode.Unreliable)
            {
                var ack = new byte[5];
                ack[0] = MSG_ACK;
                BitConverter.TryWriteBytes(ack.AsSpan(1, 4), seq);
                SendRaw(from, ack);
            }

            if (DecryptInbound != null)
            {
                var dec = DecryptInbound(payload);
                if (dec == null) return;
                payload = dec;
            }

            var msg = new NetworkMessage(peerId, channel, payload, delivery);

            lock (_lock)
            {
                if (delivery == DeliveryMode.Unreliable)
                {
                    _incomingQueue.Enqueue(msg);
                    return;
                }

                var rel = GetOrCreateReliabilityState(peerId);
                if (delivery == DeliveryMode.ReliableUnordered)
                {
                    if (!rel.RecentUnorderedSet.Add(seq))
                        return; // Duplicate

                    rel.RecentUnorderedOrder.Enqueue(seq);
                    while (rel.RecentUnorderedOrder.Count > MaxRecentUnordered)
                        rel.RecentUnorderedSet.Remove(rel.RecentUnorderedOrder.Dequeue());

                    _incomingQueue.Enqueue(msg);
                    return;
                }

                // DeliveryMode.ReliableOrdered: deduplicate and deliver strictly in sequence order.
                if (seq < rel.ExpectedOrderedSeq)
                    return; // Duplicate of already-delivered packet

                if (seq == rel.ExpectedOrderedSeq)
                {
                    _incomingQueue.Enqueue(msg);
                    rel.ExpectedOrderedSeq++;
                    while (rel.OrderedBuffer.TryGetValue(rel.ExpectedOrderedSeq, out var buffered))
                    {
                        rel.OrderedBuffer.Remove(rel.ExpectedOrderedSeq);
                        _incomingQueue.Enqueue(buffered);
                        rel.ExpectedOrderedSeq++;
                    }
                    return;
                }

                // Out-of-order future packet: buffer within sliding window
                if (seq - rel.ExpectedOrderedSeq < MaxReorderBuffer && !rel.OrderedBuffer.ContainsKey(seq))
                    rel.OrderedBuffer[seq] = msg;
            }
        }

        private void HandleAck(IPEndPoint from, byte[] data)
        {
            if (data.Length < 5) return;
            int peerId = FindPeerByEndPoint(from);
            if (peerId < 0) return;
            uint seq = BitConverter.ToUInt32(data, 1);
            lock (_pendingAcks)
                _pendingAcks.Remove((peerId, seq));
        }

        private void HandleDisconnect(IPEndPoint from)
        {
            int peerId = FindPeerByEndPoint(from);
            if (peerId < 0) return;
            if (_peers.TryGetValue(peerId, out var peer))
            {
                peer.State = ConnectionState.Disconnected;
                _peers.Remove(peerId);
                ClearPeerReliability(peerId);
                OnPeerDisconnected?.Invoke(peer, "Remote disconnect");
                Log.Info($"[Network] Peer {peerId} disconnected.");
            }
        }

        private void HandlePing(IPEndPoint from, byte[] data)
        {
            if (data.Length >= 9)
            {
                var pong = new byte[9];
                pong[0] = MSG_PONG;
                Buffer.BlockCopy(data, 1, pong, 1, 8);
                SendRaw(from, pong);
            }
            else
            {
                SendRaw(from, new[] { MSG_PONG });
            }
        }

        private void HandlePong(IPEndPoint from, byte[] data)
        {
            int peerId = FindPeerByEndPoint(from);
            if (peerId < 0 || !_peers.TryGetValue(peerId, out var peer))
                return;

            var now = DateTime.UtcNow;
            if (data.Length >= 9)
            {
                long sentTicks = BitConverter.ToInt64(data, 1);
                if (sentTicks > 0 && sentTicks <= now.Ticks)
                {
                    peer.Latency = (now - new DateTime(sentTicks, DateTimeKind.Utc)).TotalMilliseconds;
                    return;
                }
            }

            if (peer.LastPingSentUtc.HasValue)
            {
                double rtt = (now - peer.LastPingSentUtc.Value).TotalMilliseconds;
                if (rtt >= 0)
                    peer.Latency = rtt;
            }
        }

        private void RetryPending()
        {
            List<(IPEndPoint target, byte[] data)>? toResend = null;
            var now = DateTime.UtcNow;

            lock (_pendingAcks)
            {
                if (_pendingAcks.Count == 0) return;

                List<(int peerId, uint seq)>? toGiveUp = null;
                List<((int peerId, uint seq) key, PendingAck updated)>? toUpdate = null;

                foreach (var (key, info) in _pendingAcks)
                {
                    if ((now - info.SentTimeUtc).TotalMilliseconds < RetryIntervalMs)
                        continue;

                    if (info.Retries >= MaxRetryAttempts || !_peers.ContainsKey(info.PeerId))
                    {
                        toGiveUp ??= new List<(int, uint)>();
                        toGiveUp.Add(key);
                        continue;
                    }

                    toResend ??= new List<(IPEndPoint, byte[])>();
                    toResend.Add((info.Target, info.Data));

                    toUpdate ??= new List<((int, uint), PendingAck)>();
                    toUpdate.Add((key, new PendingAck(info.Target, info.PeerId, info.Data, now, info.Retries + 1)));
                }

                if (toUpdate != null)
                {
                    foreach (var (key, updated) in toUpdate)
                        _pendingAcks[key] = updated;
                }

                if (toGiveUp != null)
                {
                    foreach (var key in toGiveUp)
                    {
                        _pendingAcks.Remove(key);
                        Log.Warning($"[Network] Reliable packet seq={key.seq} to peer {key.peerId} dropped after {MaxRetryAttempts} retries.");
                    }
                }
            }

            if (toResend != null)
            {
                foreach (var (target, packet) in toResend)
                    SendRaw(target, packet);
            }
        }

        private PeerReliabilityState GetOrCreateReliabilityState(int peerId)
        {
            if (!_peerReliability.TryGetValue(peerId, out var state))
            {
                state = new PeerReliabilityState();
                _peerReliability[peerId] = state;
            }
            return state;
        }

        private void ClearPeerReliability(int peerId)
        {
            lock (_lock)
                _peerReliability.Remove(peerId);

            lock (_pendingAcks)
            {
                List<(int, uint)>? remove = null;
                foreach (var key in _pendingAcks.Keys)
                {
                    if (key.peerId == peerId)
                    {
                        remove ??= new List<(int, uint)>();
                        remove.Add(key);
                    }
                }
                if (remove != null)
                {
                    foreach (var k in remove)
                        _pendingAcks.Remove(k);
                }
            }
        }

        private void TouchPeerByEndPoint(IPEndPoint from)
        {
            int id = FindPeerByEndPoint(from);
            if (id < 0) return;
            if (_peers.TryGetValue(id, out var peer) &&
                (peer.State == ConnectionState.Connected || peer.State == ConnectionState.Connecting))
                peer.LastHeardUtc = DateTime.UtcNow;
        }

        private static IPEndPoint NormalizeEndPoint(IPEndPoint ep)
        {
            var addr = ep.Address;
            if (addr.AddressFamily == AddressFamily.InterNetworkV6 && addr.IsIPv4MappedToIPv6)
                addr = addr.MapToIPv4();
            return new IPEndPoint(addr, ep.Port);
        }

        private static bool EndPointsMatch(IPEndPoint a, IPEndPoint b)
        {
            if (a.Port != b.Port) return false;
            var aa = a.Address;
            var bb = b.Address;
            if (aa.AddressFamily == AddressFamily.InterNetworkV6 && aa.IsIPv4MappedToIPv6)
                aa = aa.MapToIPv4();
            if (bb.AddressFamily == AddressFamily.InterNetworkV6 && bb.IsIPv4MappedToIPv6)
                bb = bb.MapToIPv4();
            return aa.Equals(bb);
        }

        private int FindPeerByEndPoint(IPEndPoint ep)
        {
            foreach (var (id, peer) in _peers)
            {
                if (EndPointsMatch(peer.EndPoint, ep)) return id;
            }
            return -1;
        }

        private void UpdateTimeoutsAndKeepalive()
        {
            if (!_running || _udp == null) return;
            var now = DateTime.UtcNow;

            if (_isServer)
            {
                if ((now - _lastServerWidePingUtc).TotalSeconds >= ServerPingIntervalSeconds)
                {
                    _lastServerWidePingUtc = now;
                    foreach (var peer in _peers.Values)
                    {
                        if (peer.State == ConnectionState.Connected)
                        {
                            peer.LastPingSentUtc = now;
                            var ping = new byte[9];
                            ping[0] = MSG_PING;
                            BitConverter.TryWriteBytes(ping.AsSpan(1, 8), now.Ticks);
                            try { SendRaw(peer.EndPoint, ping); } catch { }
                        }
                    }
                }

                var serverPeerIds = new List<int>(_peers.Keys);
                foreach (var id in serverPeerIds)
                {
                    if (!_peers.TryGetValue(id, out var peer)) continue;
                    if (peer.State != ConnectionState.Connected) continue;
                    if ((now - peer.LastHeardUtc).TotalSeconds > PeerIdleTimeoutSeconds)
                        DropPeer(id, peer, "Timed out (no packets)");
                }
            }
            else
            {
                var clientPeerIds = new List<int>(_peers.Keys);
                foreach (var id in clientPeerIds)
                {
                    if (!_peers.TryGetValue(id, out var peer)) continue;
                    if (peer.State == ConnectionState.Connecting &&
                        (now - peer.ConnectedAt).TotalSeconds > ClientConnectTimeoutSeconds)
                    {
                        DropPeer(id, peer, "Connection handshake timed out");
                        continue;
                    }
                    if (peer.State == ConnectionState.Connected &&
                        (now - peer.LastHeardUtc).TotalSeconds > PeerIdleTimeoutSeconds)
                        DropPeer(id, peer, "Timed out (server silent)");
                }
            }
        }

        private void DropPeer(int peerId, NetworkPeer peer, string reason)
        {
            try
            {
                if (peer.State == ConnectionState.Connected)
                    SendRaw(peer.EndPoint, new[] { MSG_DISCONNECT });
            }
            catch { /* best-effort */ }

            peer.State = ConnectionState.Disconnected;
            _peers.Remove(peerId);
            ClearPeerReliability(peerId);
            OnPeerDisconnected?.Invoke(peer, reason);
            Log.Info($"[Network] Peer {peerId} closed: {reason}");
        }

        private void SendRaw(IPEndPoint target, byte[] data)
        {
            if (_relayEndPoint != null && !string.IsNullOrEmpty(_relaySession))
            {
                try
                {
                    using var ms = new MemoryStream();
                    using var bw = new BinaryWriter(ms, Encoding.UTF8);
                    bw.Write(RelayMsgForward);
                    bw.Write(_relaySession);
                    bw.Write(data.Length);
                    bw.Write(data);
                    SendRawDirect(_relayEndPoint, ms.ToArray());
                }
                catch { /* ignore */ }
                return;
            }
            SendRawDirect(target, data);
        }

        private void SendRawDirect(IPEndPoint target, byte[] data)
        {
            try { _udp?.Send(data, data.Length, target); } catch { }
        }
    }
}
