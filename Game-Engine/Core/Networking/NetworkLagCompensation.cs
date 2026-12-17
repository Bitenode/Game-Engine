#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core;
using Game_Engine.Core.Component;

namespace Game_Engine.Core.Networking
{
    /// <summary>
    /// Server-side position history for rewind-style hit checks.
    /// Call <see cref="Record"/> each tick (wired from <see cref="NetworkManager.Update"/> when enabled);
    /// query with <see cref="TryGetPosition"/> using peer RTT or a command timestamp.
    /// </summary>
    public static class NetworkLagCompensation
    {
        struct Sample
        {
            public double Time;
            public Vector3 Position;
        }

        static readonly Dictionary<uint, List<Sample>> _history = new();
        static bool _enabled;
        static float _historySeconds = 1.0f;

        /// <summary>When true, <see cref="NetworkManager.Update"/> records snapshots each frame on the server.</summary>
        public static bool Enabled
        {
            get => _enabled;
            set
            {
                _enabled = value;
                if (!value) Clear();
            }
        }

        /// <summary>How many seconds of pose history to retain (default 1s).</summary>
        public static float HistorySeconds
        {
            get => _historySeconds;
            set => _historySeconds = Math.Clamp(value, 0.1f, 5f);
        }

        public static void Clear() => _history.Clear();

        /// <summary>Record current positions for all registered networked objects (call from server tick).</summary>
        public static void Record(double worldTime)
        {
            double cutoff = worldTime - _historySeconds;
            foreach (var (netId, identity) in NetworkManager.NetworkedObjects)
            {
                var go = identity.gameObject;
                if (go == null) continue;
                if (!_history.TryGetValue(netId, out var list))
                {
                    list = new List<Sample>(64);
                    _history[netId] = list;
                }
                list.Add(new Sample { Time = worldTime, Position = go.Transform.Position });
                while (list.Count > 0 && list[0].Time < cutoff)
                    list.RemoveAt(0);
            }
        }

        /// <summary>
        /// Interpolate the object's position at <paramref name="worldTime"/> from recorded samples.
        /// </summary>
        public static bool TryGetPosition(uint netId, double worldTime, out Vector3 position)
        {
            position = default;
            if (!_history.TryGetValue(netId, out var list) || list.Count == 0)
                return false;

            if (worldTime <= list[0].Time)
            {
                position = list[0].Position;
                return true;
            }
            if (worldTime >= list[^1].Time)
            {
                position = list[^1].Position;
                return true;
            }

            for (int i = 1; i < list.Count; i++)
            {
                if (list[i].Time < worldTime) continue;
                var a = list[i - 1];
                var b = list[i];
                double span = b.Time - a.Time;
                float t = span > 1e-9 ? (float)((worldTime - a.Time) / span) : 0f;
                position = Lerp(a.Position, b.Position, t);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Estimate the world time a client saw when they issued a command, using peer RTT (ms).
        /// Formula: <c>now - (rttMs * 0.5 + extraBufferMs) / 1000</c>.
        /// </summary>
        public static double EstimateClientTime(double now, double rttMs, double extraBufferMs = 50.0)
            => now - (rttMs * 0.5 + extraBufferMs) / 1000.0;

        /// <summary>Server helper: RTT for a peer from transport, or 0 if unknown.</summary>
        public static double GetPeerRttMs(int peerId)
        {
            var t = NetworkManager.Transport;
            if (t == null) return 0;
            if (!t.Peers.TryGetValue(peerId, out var peer)) return 0;
            return peer.Latency;
        }

        /// <summary>
        /// Convenience: resolve hit position for <paramref name="targetNetId"/> at the time
        /// <paramref name="attackerPeerId"/> likely perceived, given current <paramref name="now"/>.
        /// </summary>
        public static bool TryGetRewoundPosition(uint targetNetId, int attackerPeerId, double now, out Vector3 position)
        {
            double rtt = GetPeerRttMs(attackerPeerId);
            double t = EstimateClientTime(now, rtt);
            return TryGetPosition(targetNetId, t, out position);
        }

        static Vector3 Lerp(Vector3 a, Vector3 b, float t)
            => new(
                a.X + (b.X - a.X) * t,
                a.Y + (b.Y - a.Y) * t,
                a.Z + (b.Z - a.Z) * t);
    }
}
