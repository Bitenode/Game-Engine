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
    /// <summary>
    /// Lightweight UDP session relay for NAT traversal assistance.
    /// Peers connect with a session code; the relay forwards datagrams between members.
    /// Not a full TURN/ICE stack — use for private games or as a hook point for Steam/EOS relays.
    /// </summary>
    public sealed class NetworkRelayServer : IDisposable
    {
        const byte MsgJoin = 1;
        const byte MsgJoined = 2;
        const byte MsgForward = 3;
        const byte MsgLeave = 4;

        readonly object _lock = new();
        readonly Dictionary<string, List<RelayPeer>> _sessions = new(StringComparer.OrdinalIgnoreCase);
        UdpClient? _udp;
        Thread? _thread;
        volatile bool _running;

        public int Port { get; private set; }
        public bool IsRunning => _running;

        public void Start(int port = 7778)
        {
            if (_running) return;
            Port = port;
            _udp = new UdpClient(port);
            _running = true;
            _thread = new Thread(ReceiveLoop) { IsBackground = true, Name = "NetworkRelay" };
            _thread.Start();
            Log.Info($"[NetworkRelay] Listening on UDP {port}.");
        }

        public void Stop()
        {
            _running = false;
            try { _udp?.Close(); } catch { /* ignore */ }
            _udp = null;
            lock (_lock) _sessions.Clear();
        }

        public void Dispose() => Stop();

        void ReceiveLoop()
        {
            while (_running && _udp != null)
            {
                try
                {
                    var remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] data = _udp.Receive(ref remote);
                    if (data.Length < 1) continue;
                    HandlePacket(data, remote);
                }
                catch (SocketException) { if (!_running) break; }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex)
                {
                    if (_running) Log.Warning($"[NetworkRelay] {ex.Message}");
                }
            }
        }

        void HandlePacket(byte[] data, IPEndPoint from)
        {
            byte type = data[0];
            if (type == MsgJoin)
            {
                if (data.Length < 3) return;
                using var ms = new MemoryStream(data, 1, data.Length - 1);
                using var br = new BinaryReader(ms, Encoding.UTF8);
                string session = br.ReadString();
                if (string.IsNullOrWhiteSpace(session) || session.Length > 64) return;
                session = session.Trim();

                RelayPeer peer;
                lock (_lock)
                {
                    if (!_sessions.TryGetValue(session, out var list))
                    {
                        list = new List<RelayPeer>();
                        _sessions[session] = list;
                    }
                    // Replace same endpoint
                    list.RemoveAll(p => EndpointsEqual(p.EndPoint, from));
                    peer = new RelayPeer { EndPoint = Normalize(from), Slot = (byte)list.Count };
                    list.Add(peer);
                }

                using var oms = new MemoryStream();
                using var bw = new BinaryWriter(oms, Encoding.UTF8);
                bw.Write(MsgJoined);
                bw.Write(peer.Slot);
                bw.Write(session);
                _udp?.Send(oms.ToArray(), (int)oms.Length, from);
                return;
            }

            if (type == MsgForward)
            {
                if (data.Length < 4) return;
                string session;
                byte[] payload;
                using (var ms = new MemoryStream(data, 1, data.Length - 1))
                using (var br = new BinaryReader(ms, Encoding.UTF8))
                {
                    session = br.ReadString();
                    int len = br.ReadInt32();
                    if (len < 0 || len > 64 * 1024) return;
                    payload = br.ReadBytes(len);
                }

                List<RelayPeer>? members;
                lock (_lock)
                    _sessions.TryGetValue(session, out members);
                if (members == null) return;

                foreach (var m in members)
                {
                    if (EndpointsEqual(m.EndPoint, from)) continue;
                    try
                    {
                        // Wrap as MsgForward so clients unwrap consistently
                        using var oms = new MemoryStream();
                        using var bw = new BinaryWriter(oms, Encoding.UTF8);
                        bw.Write(MsgForward);
                        bw.Write(session);
                        bw.Write(payload.Length);
                        bw.Write(payload);
                        _udp?.Send(oms.ToArray(), (int)oms.Length, m.EndPoint);
                    }
                    catch { /* ignore */ }
                }
            }
        }

        static IPEndPoint Normalize(IPEndPoint ep)
            => new(ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address, ep.Port);

        static bool EndpointsEqual(IPEndPoint a, IPEndPoint b)
            => a.Port == b.Port && a.Address.Equals(b.Address);

        sealed class RelayPeer
        {
            public IPEndPoint EndPoint = null!;
            public byte Slot;
        }
    }

    /// <summary>
    /// Client-side helper that tunnels <see cref="NetworkTransport"/> packets through a <see cref="NetworkRelayServer"/>.
    /// Prefer platform relays (Steam Networking Sockets, EOS) for production; this is a built-in fallback.
    /// </summary>
    public static class NetworkNat
    {
        /// <summary>Optional relay host for <see cref="NetworkManager.StartClientViaRelay"/>.</summary>
        public static string? DefaultRelayHost { get; set; }

        /// <summary>Default relay port (7778).</summary>
        public static int DefaultRelayPort { get; set; } = 7778;

        /// <summary>
        /// Extension point: set to integrate Steam / EOS / custom ICE. When non-null,
        /// <see cref="NetworkManager.StartClientViaRelay"/> prefers this callback.
        /// </summary>
        public static Func<string /*session*/, bool>? PlatformRelayConnect { get; set; }
    }
}
