#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Game_Engine.Core.Networking
{
    /// <summary>One LAN game advertisement heard via UDP broadcast.</summary>
    public sealed class LanGameInfo
    {
        public string Name { get; init; } = "";
        public string Host { get; init; } = "";
        public int Port { get; init; }
        public int Players { get; init; }
        public int MaxPlayers { get; init; }
        public string Scene { get; init; } = "";
        public DateTime LastSeenUtc { get; set; }
    }

    /// <summary>
    /// Lightweight LAN host advertisement / discovery over UDP broadcast (not matchmaking, not NAT).
    /// Default discovery port is <see cref="DefaultDiscoveryPort"/> (game port + offset convention: 7777 → 17777).
    /// </summary>
    public sealed class LanDiscovery : IDisposable
    {
        public const int DefaultDiscoveryPort = 17777;
        const string Magic = "GE_LAN_V1";

        readonly object _lock = new();
        readonly Dictionary<string, LanGameInfo> _games = new(StringComparer.OrdinalIgnoreCase);
        UdpClient? _udp;
        Thread? _thread;
        volatile bool _running;
        string? _advertisePayload;
        DateTime _lastAdvertiseUtc;
        double _advertiseIntervalSeconds = 2.0;

        /// <summary>Raised on the poll/receive thread when a new or updated advertisement is parsed.</summary>
        public event Action<LanGameInfo>? GameFound;

        /// <summary>Games heard within <see cref="StaleAfterSeconds"/>.</summary>
        public IReadOnlyList<LanGameInfo> Games
        {
            get
            {
                lock (_lock)
                {
                    PruneStale_NoLock();
                    return new List<LanGameInfo>(_games.Values);
                }
            }
        }

        /// <summary>Drop advertisements older than this many seconds (default 6).</summary>
        public double StaleAfterSeconds { get; set; } = 6.0;

        /// <summary>Start listening (and optionally advertising) on <paramref name="discoveryPort"/>.</summary>
        public void Start(int discoveryPort = DefaultDiscoveryPort)
        {
            if (_running) return;
            _udp = new UdpClient();
            _udp.EnableBroadcast = true;
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, discoveryPort));
            _running = true;
            _thread = new Thread(ReceiveLoop) { IsBackground = true, Name = "LanDiscovery" };
            _thread.Start();
        }

        /// <summary>
        /// Host: begin broadcasting an advertisement. Call <see cref="Start"/> first (or this starts listening).
        /// Update <paramref name="players"/> by calling again when lobby size changes.
        /// </summary>
        public void Advertise(
            string gameName,
            int gamePort,
            int players = 1,
            int maxPlayers = 8,
            string? scene = null,
            string? hostAddress = null,
            double intervalSeconds = 2.0,
            int discoveryPort = DefaultDiscoveryPort)
        {
            if (!_running)
                Start(discoveryPort);

            string host = hostAddress ?? GuessLocalIpv4() ?? "127.0.0.1";
            var dto = new AdvertiseDto
            {
                Magic = Magic,
                Name = gameName ?? "Game",
                Host = host,
                Port = gamePort,
                Players = players,
                MaxPlayers = maxPlayers,
                Scene = scene ?? ""
            };
            _advertisePayload = JsonSerializer.Serialize(dto);
            _advertiseIntervalSeconds = Math.Clamp(intervalSeconds, 0.5, 30.0);
            _lastAdvertiseUtc = DateTime.MinValue;
        }

        /// <summary>Stop advertising (keep listening until <see cref="Dispose"/> / <see cref="Stop"/>).</summary>
        public void StopAdvertising() => _advertisePayload = null;

        public void Stop()
        {
            _running = false;
            try { _udp?.Close(); } catch { /* ignore */ }
            _udp = null;
            _advertisePayload = null;
            lock (_lock) _games.Clear();
        }

        public void Dispose() => Stop();

        /// <summary>Pump advertisements and prune stale entries; call from the game loop while browsing.</summary>
        public void Update()
        {
            if (!_running) return;
            MaybeSendAdvertise();
            lock (_lock) PruneStale_NoLock();
        }

        void MaybeSendAdvertise()
        {
            var payload = _advertisePayload;
            if (payload == null || _udp == null) return;
            var now = DateTime.UtcNow;
            if ((now - _lastAdvertiseUtc).TotalSeconds < _advertiseIntervalSeconds) return;
            _lastAdvertiseUtc = now;
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(payload);
                _udp.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Broadcast, ((IPEndPoint)_udp.Client.LocalEndPoint!).Port));
            }
            catch (Exception ex)
            {
                Log.Warning($"[LanDiscovery] Advertise failed: {ex.Message}");
            }
        }

        void ReceiveLoop()
        {
            while (_running && _udp != null)
            {
                try
                {
                    var remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] data = _udp.Receive(ref remote);
                    if (data == null || data.Length == 0) continue;
                    string json = Encoding.UTF8.GetString(data);
                    AdvertiseDto? dto;
                    try { dto = JsonSerializer.Deserialize<AdvertiseDto>(json); }
                    catch { continue; }
                    if (dto == null || dto.Magic != Magic || dto.Port <= 0) continue;

                    var info = new LanGameInfo
                    {
                        Name = dto.Name ?? "Game",
                        Host = string.IsNullOrWhiteSpace(dto.Host) ? remote.Address.ToString() : dto.Host,
                        Port = dto.Port,
                        Players = dto.Players,
                        MaxPlayers = dto.MaxPlayers,
                        Scene = dto.Scene ?? "",
                        LastSeenUtc = DateTime.UtcNow
                    };
                    string key = $"{info.Host}:{info.Port}";
                    lock (_lock) _games[key] = info;
                    GameFound?.Invoke(info);
                }
                catch (SocketException)
                {
                    if (!_running) break;
                }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex)
                {
                    if (_running)
                        Log.Warning($"[LanDiscovery] Receive error: {ex.Message}");
                }
            }
        }

        void PruneStale_NoLock()
        {
            var cutoff = DateTime.UtcNow.AddSeconds(-StaleAfterSeconds);
            var remove = new List<string>();
            foreach (var kv in _games)
            {
                if (kv.Value.LastSeenUtc < cutoff)
                    remove.Add(kv.Key);
            }
            foreach (var k in remove)
                _games.Remove(k);
        }

        static string? GuessLocalIpv4()
        {
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Connect("8.8.8.8", 65530);
                if (socket.LocalEndPoint is IPEndPoint ep)
                    return ep.Address.ToString();
            }
            catch { /* ignore */ }
            return null;
        }

        sealed class AdvertiseDto
        {
            public string Magic { get; set; } = "";
            public string Name { get; set; } = "";
            public string Host { get; set; } = "";
            public int Port { get; set; }
            public int Players { get; set; }
            public int MaxPlayers { get; set; }
            public string Scene { get; set; } = "";
        }
    }
}
