#nullable enable
using System;
using System.Collections.Generic;
using System.Net;

namespace Game_Engine.Core.Networking
{
    /// <summary>
    /// Server connection limits, kick, and simple IP ban list.
    /// Set <see cref="MaxPlayers"/> before <see cref="NetworkManager.StartServer"/> (also applied when
    /// <see cref="NetworkManager.ApplyServerAdminToTransport"/> runs at start).
    /// </summary>
    public static class NetworkServerAdmin
    {
        static readonly HashSet<string> _bannedHosts = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Max simultaneous client peers (0 = unlimited). Synced onto <see cref="NetworkTransport.MaxPlayers"/>.
        /// </summary>
        public static int MaxPlayers { get; set; }

        /// <summary>Current ban count.</summary>
        public static int BanCount
        {
            get { lock (_bannedHosts) return _bannedHosts.Count; }
        }

        /// <summary>Clear all bans.</summary>
        public static void ClearBans()
        {
            lock (_bannedHosts) _bannedHosts.Clear();
        }

        /// <summary>Ban a host/IP string (e.g. <c>192.168.1.10</c>). Does not kick an active peer by itself.</summary>
        public static void BanHost(string hostOrIp)
        {
            if (string.IsNullOrWhiteSpace(hostOrIp)) return;
            lock (_bannedHosts)
                _bannedHosts.Add(NormalizeHost(hostOrIp));
        }

        /// <summary>Remove a ban entry.</summary>
        public static bool UnbanHost(string hostOrIp)
        {
            if (string.IsNullOrWhiteSpace(hostOrIp)) return false;
            lock (_bannedHosts)
                return _bannedHosts.Remove(NormalizeHost(hostOrIp));
        }

        /// <summary>True when this endpoint's address is banned.</summary>
        public static bool IsBanned(IPEndPoint ep)
        {
            if (ep == null) return false;
            string host = NormalizeHost(ep.Address.ToString());
            lock (_bannedHosts)
                return _bannedHosts.Contains(host);
        }

        /// <summary>True when the host/IP string is banned.</summary>
        public static bool IsBanned(string hostOrIp)
        {
            if (string.IsNullOrWhiteSpace(hostOrIp)) return false;
            lock (_bannedHosts)
                return _bannedHosts.Contains(NormalizeHost(hostOrIp));
        }

        /// <summary>Server: disconnect a peer (sends best-effort <c>MSG_DISCONNECT</c>).</summary>
        public static bool Kick(int peerId, string reason = "Kicked")
        {
            if (!NetworkManager.IsServer || NetworkManager.Transport == null)
                return false;
            if (!NetworkManager.Transport.Peers.ContainsKey(peerId))
                return false;
            Log.Info($"[ServerAdmin] Kick peer {peerId}: {reason}");
            NetworkManager.Transport.Disconnect(peerId);
            return true;
        }

        /// <summary>Server: ban the peer's address and disconnect.</summary>
        public static bool BanAndKick(int peerId, string reason = "Banned")
        {
            if (!NetworkManager.IsServer || NetworkManager.Transport == null)
                return false;
            if (!NetworkManager.Transport.Peers.TryGetValue(peerId, out var peer))
                return false;
            BanHost(peer.EndPoint.Address.ToString());
            return Kick(peerId, reason);
        }

        /// <summary>Wire max-players + ban policy onto a transport (called from <see cref="NetworkManager"/>).</summary>
        public static void AttachTo(NetworkTransport transport)
        {
            if (transport == null) return;
            transport.MaxPlayers = Math.Max(0, MaxPlayers);
            transport.ShouldRejectConnect = ep => IsBanned(ep);
        }

        static string NormalizeHost(string hostOrIp)
        {
            string s = hostOrIp.Trim();
            if (IPAddress.TryParse(s, out var addr))
            {
                // Strip IPv4-mapped IPv6 so bans match dual-stack endpoints.
                if (addr.IsIPv4MappedToIPv6)
                    addr = addr.MapToIPv4();
                return addr.ToString();
            }
            return s;
        }
    }
}
