#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Game_Engine.Core.Networking
{
    /// <summary>
    /// Listen-server host migration: server broadcasts a peer roster (id + endpoint);
    /// when the host disconnects, the lowest surviving client peer id promotes to server and others reconnect.
    /// </summary>
    public static class NetworkHostMigration
    {
        static readonly List<RosterEntry> _roster = new();
        static bool _migrating;
        static float _rosterAccum;
        static string? _pendingScene;

        public static bool Enabled { get; set; }

        /// <summary>Seconds between roster broadcasts while hosting (default 3).</summary>
        public static float RosterIntervalSeconds { get; set; } = 3f;

        public static event Action<int /*newHostPeerId*/, string /*host*/, int /*port*/>? OnMigrationStarted;
        public static event Action? OnBecameNewHost;

        struct RosterEntry
        {
            public int PeerId;
            public string Address;
            public int Port;
        }

        internal static void Reset()
        {
            _roster.Clear();
            _migrating = false;
            _rosterAccum = 0f;
            _pendingScene = null;
        }

        internal static void Tick(float dt)
        {
            if (!Enabled || !NetworkManager.IsServer) return;
            _rosterAccum += dt;
            if (_rosterAccum < Math.Max(1f, RosterIntervalSeconds)) return;
            _rosterAccum = 0f;
            NetworkManager.ServerBroadcastHostRoster();
        }

        internal static void ApplyRoster(BinaryReader br)
        {
            try
            {
                int count = br.ReadInt32();
                var list = new List<RosterEntry>(Math.Max(0, count));
                for (int i = 0; i < count; i++)
                {
                    int id = br.ReadInt32();
                    string addr = br.ReadString();
                    int port = br.ReadInt32();
                    if (id < 0 || port <= 0 || string.IsNullOrWhiteSpace(addr)) continue;
                    list.Add(new RosterEntry { PeerId = id, Address = addr.Trim(), Port = port });
                }
                _roster.Clear();
                _roster.AddRange(list);
            }
            catch (Exception ex)
            {
                Log.Warning($"[HostMigration] Roster parse: {ex.Message}");
            }
        }

        /// <summary>Call when the local client loses the server connection.</summary>
        internal static void HandleServerLost()
        {
            if (!Enabled || _migrating || NetworkManager.IsServer) return;
            if (_roster.Count == 0)
            {
                Log.Warning("[HostMigration] Server lost and no roster — cannot migrate.");
                return;
            }

            int local = NetworkManager.LocalPeerId;
            int bestId = int.MaxValue;
            RosterEntry? best = null;
            foreach (var e in _roster)
            {
                if (e.PeerId <= 0) continue;
                if (e.PeerId < bestId)
                {
                    bestId = e.PeerId;
                    best = e;
                }
            }
            if (best == null)
            {
                Log.Warning("[HostMigration] No eligible host candidate.");
                return;
            }

            _migrating = true;
            _pendingScene = NetworkManager.ExpectedSceneName;
            string host = best.Value.Address;
            int port = best.Value.Port;
            bool keepEnabled = Enabled;
            OnMigrationStarted?.Invoke(bestId, host, port);

            NetworkManager.Stop();
            Enabled = keepEnabled;

            if (local == bestId)
            {
                Log.Info($"[HostMigration] Local peer {local} promoting to host on port {port}.");
                if (!string.IsNullOrWhiteSpace(_pendingScene))
                    NetworkManager.ExpectedSceneName = _pendingScene!;
                NetworkManager.StartServer(port);
                OnBecameNewHost?.Invoke();
                if (!string.IsNullOrWhiteSpace(_pendingScene) && !SceneManager.IsSceneLoaded(_pendingScene))
                    SceneManager.LoadScene(_pendingScene);
            }
            else
            {
                Log.Info($"[HostMigration] Reconnecting to new host {host}:{port} (peer {bestId}).");
                NetworkJoinFlow.Join(host, port, _pendingScene, sendReadyAfterSceneLoad: true);
            }
            _migrating = false;
        }
    }
}
