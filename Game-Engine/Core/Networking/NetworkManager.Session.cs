#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Game_Engine.Core.Component;

namespace Game_Engine.Core.Networking
{
    /// <summary>
    /// Partial <see cref="NetworkManager"/>: scene-ready handshake and reconnect grace / peer slot reclaim.
    /// </summary>
    public static partial class NetworkManager
    {
        static readonly Dictionary<int, bool> _peerReady = new();
        static readonly Dictionary<int, string> _peerReconnectTokens = new();
        static readonly List<PendingReconnectSlot> _pendingReconnects = new();
        static string? _localReconnectToken;
        static string? _pendingReclaimToken;
        static bool _localMarkedReady;

        /// <summary>
        /// Scene name clients should load after connect (sent in session assign). Empty = client decides.
        /// </summary>
        public static string ExpectedSceneName { get; set; } = "";

        /// <summary>
        /// When true, server tracks <see cref="MarkClientReady"/> / <see cref="SendClientReady"/> and raises
        /// <see cref="OnAllClientsReady"/> once every connected client (peer id &gt; 0) has reported ready.
        /// </summary>
        public static bool RequireClientReady { get; set; }

        /// <summary>
        /// Seconds to keep a disconnecting peer's owned runtime spawns before despawn (0 = off).
        /// When &gt; 0, overrides immediate <see cref="DespawnOwnedRuntimeSpawnsOnDisconnect"/> for that peer
        /// and allows <see cref="SendReconnectClaim"/> with the prior session token.
        /// </summary>
        public static float ReconnectGraceSeconds { get; set; }

        /// <summary>Token assigned to this peer for reconnect reclaim (clients). Null when offline.</summary>
        public static string? LocalReconnectToken => _localReconnectToken;

        /// <summary>True after this client has sent ready (or server is always ready).</summary>
        public static bool LocalIsReady => IsServer || _localMarkedReady;

        /// <summary>Server → client after UDP connect: token, expected scene, require-ready flag.</summary>
        public static event Action<string /*token*/, string /*expectedScene*/, bool /*requireReady*/>? OnSessionAssigned;

        /// <summary>Ready status for a peer changed (server and clients).</summary>
        public static event Action<int /*peerId*/, bool /*ready*/>? OnPeerReadyChanged;

        /// <summary>All connected clients have marked ready (server and clients).</summary>
        public static event Action? OnAllClientsReady;

        /// <summary>Reconnect claim result for the local client.</summary>
        public static event Action<bool /*success*/>? OnReconnectClaimResult;

        sealed class PendingReconnectSlot
        {
            public string Token = "";
            public int FormerPeerId;
            public DateTime ExpireUtc;
            public List<uint> OwnedNetIds = new();
        }

        internal enum SessionOp : byte
        {
            Assign = 1,
            ClientReady = 2,
            PeerReadyStatus = 3,
            AllReady = 4,
            Reclaim = 5,
            ReclaimResult = 6
        }

        static void ResetSessionState()
        {
            _peerReady.Clear();
            _peerReconnectTokens.Clear();
            _pendingReconnects.Clear();
            _localReconnectToken = null;
            _pendingReclaimToken = null;
            _localMarkedReady = false;
            ExpectedSceneName = "";
            RequireClientReady = false;
            ReconnectGraceSeconds = 0f;
        }

        /// <summary>Client: queue a reconnect token to claim immediately after the next connect.</summary>
        public static void SetPendingReconnectClaim(string? token)
            => _pendingReclaimToken = string.IsNullOrWhiteSpace(token) ? null : token.Trim();

        /// <summary>Client: mark this peer ready for the expected scene (reliable).</summary>
        public static void SendClientReady(string? sceneName = null)
        {
            if (!IsClient || _transport == null) return;
            string scene = sceneName ?? SceneManager.CurrentSceneName ?? ExpectedSceneName ?? "";
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write((byte)NetMessageType.Session);
            bw.Write((byte)SessionOp.ClientReady);
            bw.Write(scene);
            _transport.Send(0, ms.ToArray(), 1, DeliveryMode.ReliableOrdered);
            _localMarkedReady = true;
        }

        /// <summary>Server: mark a peer ready (e.g. host-as-player / listen server tooling).</summary>
        public static void MarkClientReady(int peerId, bool ready = true)
        {
            if (!IsServer) return;
            SetPeerReadyInternal(peerId, ready, broadcast: true);
        }

        /// <summary>Client: attempt to reclaim ownership from a prior session token.</summary>
        public static void SendReconnectClaim(string token)
        {
            if (!IsClient || _transport == null || string.IsNullOrWhiteSpace(token)) return;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write((byte)NetMessageType.Session);
            bw.Write((byte)SessionOp.Reclaim);
            bw.Write(token.Trim());
            _transport.Send(0, ms.ToArray(), 1, DeliveryMode.ReliableOrdered);
        }

        static void TickSession()
        {
            if (!IsServer || ReconnectGraceSeconds <= 0f) return;
            var now = DateTime.UtcNow;
            for (int i = _pendingReconnects.Count - 1; i >= 0; i--)
            {
                var slot = _pendingReconnects[i];
                if (slot.ExpireUtc > now) continue;
                foreach (var netId in slot.OwnedNetIds)
                {
                    if (_networkedObjects.TryGetValue(netId, out var ni) && _spawnCatalog.ContainsKey(netId))
                        ServerDespawn(ni);
                }
                _pendingReconnects.RemoveAt(i);
            }
        }

        static void OnSessionPeerConnected(NetworkPeer peer)
        {
            if (!IsServer) return;
            if (peer.PeerId == 0) return;

            string token = Guid.NewGuid().ToString("N");
            _peerReconnectTokens[peer.PeerId] = token;
            _peerReady[peer.PeerId] = !RequireClientReady;

            SendSessionAssign(peer.PeerId, token);

            if (!RequireClientReady)
                SetPeerReadyInternal(peer.PeerId, true, broadcast: true);
            else
                BroadcastPeerReady(peer.PeerId, false);
        }

        static void OnSessionPeerDisconnected(NetworkPeer peer)
        {
            if (!IsServer) return;
            _peerReady.Remove(peer.PeerId);

            if (ReconnectGraceSeconds > 0.01f
                && _peerReconnectTokens.TryGetValue(peer.PeerId, out var token)
                && !string.IsNullOrEmpty(token))
            {
                var owned = NetworkedObjects.Values
                    .Where(n => n.OwnerPeerId == peer.PeerId && _spawnCatalog.ContainsKey(n.NetworkId))
                    .Select(n => n.NetworkId)
                    .ToList();
                if (owned.Count > 0)
                {
                    _pendingReconnects.Add(new PendingReconnectSlot
                    {
                        Token = token,
                        FormerPeerId = peer.PeerId,
                        ExpireUtc = DateTime.UtcNow.AddSeconds(ReconnectGraceSeconds),
                        OwnedNetIds = owned
                    });
                }
                _peerReconnectTokens.Remove(peer.PeerId);
                return; // grace handles despawn; skip immediate disconnect despawn
            }

            _peerReconnectTokens.Remove(peer.PeerId);
        }

        /// <summary>True when disconnect should skip immediate owned-spawn despawn (grace owns it).</summary>
        static bool ShouldDeferDisconnectDespawn(NetworkPeer peer)
            => IsServer && ReconnectGraceSeconds > 0.01f;

        static void SendSessionAssign(int peerId, string token)
        {
            if (_transport == null) return;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write((byte)NetMessageType.Session);
            bw.Write((byte)SessionOp.Assign);
            bw.Write(token);
            bw.Write(ExpectedSceneName ?? "");
            bw.Write(RequireClientReady);
            _transport.Send(peerId, ms.ToArray(), 1, DeliveryMode.ReliableOrdered);
        }

        static void HandleSessionMessage(int peerId, BinaryReader br)
        {
            try
            {
                var op = (SessionOp)br.ReadByte();
                switch (op)
                {
                    case SessionOp.Assign:
                        if (!IsClient) return;
                        HandleSessionAssign(br);
                        break;
                    case SessionOp.ClientReady:
                        if (!IsServer) return;
                        HandleClientReady(peerId, br);
                        break;
                    case SessionOp.PeerReadyStatus:
                        if (!IsClient) return;
                        {
                            int p = br.ReadInt32();
                            bool ready = br.ReadBoolean();
                            _peerReady[p] = ready;
                            OnPeerReadyChanged?.Invoke(p, ready);
                        }
                        break;
                    case SessionOp.AllReady:
                        OnAllClientsReady?.Invoke();
                        break;
                    case SessionOp.Reclaim:
                        if (!IsServer) return;
                        HandleReclaim(peerId, br);
                        break;
                    case SessionOp.ReclaimResult:
                        if (!IsClient) return;
                        OnReconnectClaimResult?.Invoke(br.ReadBoolean());
                        break;
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[Network] Session message error: {ex.Message}");
            }
        }

        static void HandleSessionAssign(BinaryReader br)
        {
            string token = br.ReadString();
            string expectedScene = br.ReadString();
            bool requireReady = br.ReadBoolean();
            _localReconnectToken = token;
            if (!string.IsNullOrWhiteSpace(expectedScene))
                ExpectedSceneName = expectedScene;
            RequireClientReady = requireReady;
            OnSessionAssigned?.Invoke(token, expectedScene, requireReady);

            if (!string.IsNullOrEmpty(_pendingReclaimToken))
            {
                var claim = _pendingReclaimToken;
                _pendingReclaimToken = null;
                SendReconnectClaim(claim);
            }
        }

        static void HandleClientReady(int peerId, BinaryReader br)
        {
            string scene = br.ReadString();
            if (!string.IsNullOrWhiteSpace(ExpectedSceneName)
                && !string.IsNullOrWhiteSpace(scene)
                && !string.Equals(NormalizeSceneKey(scene), NormalizeSceneKey(ExpectedSceneName), StringComparison.OrdinalIgnoreCase))
            {
                Log.Warning($"[Network] Peer {peerId} ready for scene '{scene}' but ExpectedSceneName is '{ExpectedSceneName}'");
            }
            SetPeerReadyInternal(peerId, true, broadcast: true);
        }

        static string NormalizeSceneKey(string name)
        {
            name = name.Trim();
            if (name.EndsWith(".scene", StringComparison.OrdinalIgnoreCase))
                name = name[..^6];
            int slash = Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\'));
            if (slash >= 0) name = name[(slash + 1)..];
            return name;
        }

        static void SetPeerReadyInternal(int peerId, bool ready, bool broadcast)
        {
            _peerReady[peerId] = ready;
            OnPeerReadyChanged?.Invoke(peerId, ready);
            if (broadcast)
                BroadcastPeerReady(peerId, ready);
            if (RequireClientReady && AreAllClientsReady())
            {
                BroadcastAllReady();
                OnAllClientsReady?.Invoke();
            }
        }

        static bool AreAllClientsReady()
        {
            if (_transport == null) return false;
            foreach (var peer in _transport.Peers.Values)
            {
                if (peer.State != ConnectionState.Connected || peer.PeerId == 0)
                    continue;
                if (!_peerReady.TryGetValue(peer.PeerId, out var ready) || !ready)
                    return false;
            }
            return true;
        }

        static void BroadcastPeerReady(int peerId, bool ready)
        {
            if (_transport == null) return;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write((byte)NetMessageType.Session);
            bw.Write((byte)SessionOp.PeerReadyStatus);
            bw.Write(peerId);
            bw.Write(ready);
            _transport.SendToAll(ms.ToArray(), 1, DeliveryMode.ReliableOrdered);
        }

        static void BroadcastAllReady()
        {
            if (_transport == null) return;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write((byte)NetMessageType.Session);
            bw.Write((byte)SessionOp.AllReady);
            _transport.SendToAll(ms.ToArray(), 1, DeliveryMode.ReliableOrdered);
        }

        static void HandleReclaim(int peerId, BinaryReader br)
        {
            string token = br.ReadString();
            bool ok = false;
            for (int i = 0; i < _pendingReconnects.Count; i++)
            {
                var slot = _pendingReconnects[i];
                if (!string.Equals(slot.Token, token, StringComparison.Ordinal))
                    continue;
                if (slot.ExpireUtc < DateTime.UtcNow)
                    break;

                foreach (var netId in slot.OwnedNetIds)
                {
                    if (_networkedObjects.TryGetValue(netId, out var ni))
                        ServerTransferOwnership(ni, peerId);
                }
                _peerReconnectTokens[peerId] = token;
                _pendingReconnects.RemoveAt(i);
                ok = true;
                Log.Info($"[Network] Peer {peerId} reclaimed session slot (former {slot.FormerPeerId}).");
                break;
            }

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write((byte)NetMessageType.Session);
            bw.Write((byte)SessionOp.ReclaimResult);
            bw.Write(ok);
            _transport?.Send(peerId, ms.ToArray(), 1, DeliveryMode.ReliableOrdered);
        }
    }
}
