#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Game_Engine.Core.Component;
using Game_Engine.Core.Physics;
using SN = System.Numerics;

namespace Game_Engine.Core.Networking
{
    /// <summary>
    /// Built-in interest filters for <see cref="NetworkManager.ShouldReplicateToPeer"/>.
    /// Distance filter uses each peer's owned observer (or <see cref="SetPeerObserverPosition"/>).
    /// Layer filter uses <see cref="GameObject.Layer"/> / <see cref="PhysicsLayerMask"/>.
    /// Optional <see cref="EnableClientVisibility"/> hides local proxies that fall out of the last interest set.
    /// </summary>
    public static class NetworkInterest
    {
        static readonly Dictionary<int, SN.Vector3> _peerObservers = new();
        static readonly HashSet<uint> _clientHiddenByInterest = new();
        static readonly Dictionary<int, HashSet<uint>> _peerAoi = new();
        static bool _ownsFilter;
        static bool _clientVisibility;
        static bool _aoiEnterLeave;
        static float _aoiAccum;

        /// <summary>Default radius when an identity has <see cref="NetworkIdentity.InterestRadius"/> ≤ 0.</summary>
        public static float DefaultRadius { get; set; } = 150f;

        /// <summary>Optional include mask for layer interest (default all layers).</summary>
        public static int ReplicationLayerMask { get; set; } = -1;

        /// <summary>
        /// When true on clients, objects missing from a filtered <c>StateSync</c> are disabled
        /// (<see cref="GameObject.Enabled"/> = false) until they re-enter interest. Owned / local-player
        /// / <see cref="NetworkIdentity.AlwaysReplicate"/> objects are never hidden.
        /// </summary>
        public static bool ClientVisibilityEnabled => _clientVisibility;

        /// <summary>Clear observer overrides (called when networking stops via <see cref="Clear"/>).</summary>
        /// <summary>
        /// When true with an interest filter, server sends reliable Interest enter/leave packets
        /// so clients can show/hide proxies without waiting for the next state sync.
        /// </summary>
        public static bool AoiEnterLeaveEnabled => _aoiEnterLeave;

        public static void Clear()
        {
            RestoreClientVisibility();
            _peerObservers.Clear();
            _peerAoi.Clear();
            DefaultRadius = 150f;
            ReplicationLayerMask = -1;
            _clientVisibility = false;
            _aoiEnterLeave = false;
            _aoiAccum = 0f;
            if (_ownsFilter)
            {
                NetworkManager.ShouldReplicateToPeer = null;
                _ownsFilter = false;
            }
        }

        public static void ClearPeerAoi(int peerId) => _peerAoi.Remove(peerId);

        /// <summary>Enable server AOI enter/leave messages (call after <see cref="EnableDistanceFilter"/>).</summary>
        public static void EnableAoiEnterLeave() => _aoiEnterLeave = true;

        /// <summary>Enable client-side hide of proxies outside the last interest-filtered state sync.</summary>
        public static void EnableClientVisibility() => _clientVisibility = true;

        /// <summary>Disable client visibility culling and restore any objects this system hid.</summary>
        public static void DisableClientVisibility()
        {
            RestoreClientVisibility();
            _clientVisibility = false;
        }

        /// <summary>Server (or tools): explicit world position used as that peer's interest origin.</summary>
        public static void SetPeerObserverPosition(int peerId, SN.Vector3 worldPosition)
            => _peerObservers[peerId] = worldPosition;

        public static void ClearPeerObserverPosition(int peerId)
            => _peerObservers.Remove(peerId);

        /// <summary>
        /// Install a distance (+ optional layer) interest filter on <see cref="NetworkManager.ShouldReplicateToPeer"/>.
        /// Objects with <see cref="NetworkIdentity.AlwaysReplicate"/> always pass.
        /// </summary>
        public static void EnableDistanceFilter(float radius = 150f, int? layerMask = null)
        {
            DefaultRadius = MathF.Max(1f, radius);
            if (layerMask.HasValue)
                ReplicationLayerMask = layerMask.Value;
            NetworkManager.ShouldReplicateToPeer = Evaluate;
            _ownsFilter = true;
        }

        /// <summary>Install layer-only interest (no distance). Mask <c>-1</c> = all layers.</summary>
        public static void EnableLayerFilter(int layerMask)
        {
            ReplicationLayerMask = layerMask;
            NetworkManager.ShouldReplicateToPeer = EvaluateLayerOnly;
            _ownsFilter = true;
        }

        /// <summary>Remove the built-in filter (full broadcast resumes).</summary>
        public static void Disable()
        {
            if (!_ownsFilter) return;
            NetworkManager.ShouldReplicateToPeer = null;
            _ownsFilter = false;
        }

        static bool EvaluateLayerOnly(uint netId, int peerId)
        {
            if (!NetworkManager.NetworkedObjects.TryGetValue(netId, out var identity))
                return false;
            if (identity.AlwaysReplicate) return true;
            var go = identity.gameObject;
            if (go == null) return false;
            return PhysicsLayerMask.Includes(ReplicationLayerMask, go.Layer);
        }

        static bool Evaluate(uint netId, int peerId)
        {
            if (!NetworkManager.NetworkedObjects.TryGetValue(netId, out var identity))
                return false;
            if (identity.AlwaysReplicate) return true;

            var go = identity.gameObject;
            if (go == null) return false;
            if (!PhysicsLayerMask.Includes(ReplicationLayerMask, go.Layer))
                return false;

            if (!TryGetObserverPosition(peerId, out var observer))
                return true; // fail-open when no observer yet (late join / pre-spawn)

            float radius = identity.InterestRadius > 0.01f ? identity.InterestRadius : DefaultRadius;
            float r2 = radius * radius;
            var p = go.Transform.Position;
            float dx = (float)(p.X - observer.X);
            float dy = (float)(p.Y - observer.Y);
            float dz = (float)(p.Z - observer.Z);
            return dx * dx + dy * dy + dz * dz <= r2;
        }

        static bool TryGetObserverPosition(int peerId, out SN.Vector3 worldPos)
        {
            if (_peerObservers.TryGetValue(peerId, out worldPos))
                return true;

            NetworkIdentity? best = null;
            foreach (var ni in NetworkManager.NetworkedObjects.Values)
            {
                if (ni.OwnerPeerId != peerId || ni.gameObject == null) continue;
                if (ni.IsLocalPlayer) { best = ni; break; }
                best ??= ni;
            }

            if (best?.gameObject != null)
            {
                var p = best.gameObject.Transform.Position;
                worldPos = new SN.Vector3((float)p.X, (float)p.Y, (float)p.Z);
                return true;
            }

            worldPos = default;
            return false;
        }

        /// <summary>
        /// After a state sync that lists the currently relevant net ids, hide proxies not in the set.
        /// No-op unless <see cref="EnableClientVisibility"/> was called. Normally invoked by
        /// <see cref="NetworkManager"/> on clients; callable from tests/tools.
        /// </summary>
        public static void ApplyClientVisibility(IReadOnlyCollection<uint> visibleNetIds)
        {
            if (!_clientVisibility) return;

            var visible = visibleNetIds as HashSet<uint> ?? new HashSet<uint>(visibleNetIds);
            int localPeer = NetworkManager.LocalPeerId;
            foreach (var (netId, identity) in NetworkManager.NetworkedObjects)
            {
                bool keepVisible = identity.AlwaysReplicate
                    || identity.IsLocalPlayer
                    || (localPeer >= 0 && identity.OwnerPeerId == localPeer);
                if (keepVisible)
                {
                    if (_clientHiddenByInterest.Remove(netId))
                        TrySetEnabled(identity, true);
                    continue;
                }

                if (visible.Contains(netId))
                {
                    if (_clientHiddenByInterest.Remove(netId))
                        TrySetEnabled(identity, true);
                }
                else
                {
                    if (_clientHiddenByInterest.Add(netId))
                        TrySetEnabled(identity, false);
                }
            }
        }

        static void RestoreClientVisibility()
        {
            if (_clientHiddenByInterest.Count == 0) return;
            foreach (var netId in _clientHiddenByInterest)
            {
                if (NetworkManager.NetworkedObjects.TryGetValue(netId, out var identity))
                    TrySetEnabled(identity, true);
            }
            _clientHiddenByInterest.Clear();
        }

        static void TrySetEnabled(NetworkIdentity identity, bool enabled)
        {
            var go = identity.gameObject;
            if (go == null) return;
            go.Enabled = enabled;
        }

        /// <summary>Server: diff interest sets and send enter/leave (~4 Hz).</summary>
        internal static void TickAoi(float dt)
        {
            if (!_aoiEnterLeave || !NetworkManager.IsServer) return;
            var filter = NetworkManager.ShouldReplicateToPeer;
            if (filter == null) return;
            var transport = NetworkManager.Transport;
            if (transport == null) return;

            _aoiAccum += dt;
            if (_aoiAccum < 0.25f) return;
            _aoiAccum = 0f;

            foreach (var peer in transport.Peers.Values)
            {
                if (peer.State != ConnectionState.Connected || peer.PeerId == 0) continue;
                if (!_peerAoi.TryGetValue(peer.PeerId, out var prev))
                {
                    prev = new HashSet<uint>();
                    _peerAoi[peer.PeerId] = prev;
                }

                var next = new HashSet<uint>();
                foreach (var netId in NetworkManager.NetworkedObjects.Keys)
                {
                    try
                    {
                        if (filter(netId, peer.PeerId))
                            next.Add(netId);
                    }
                    catch { /* ignore */ }
                }

                var entered = new List<uint>();
                var left = new List<uint>();
                foreach (var id in next)
                    if (!prev.Contains(id)) entered.Add(id);
                foreach (var id in prev)
                    if (!next.Contains(id)) left.Add(id);

                if (entered.Count > 0 || left.Count > 0)
                    SendInterestDelta(peer.PeerId, entered, left);

                _peerAoi[peer.PeerId] = next;
            }
        }

        static void SendInterestDelta(int peerId, List<uint> entered, List<uint> left)
        {
            var transport = NetworkManager.Transport;
            if (transport == null) return;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write((byte)11); // NetMessageType.Interest
            bw.Write(entered.Count);
            foreach (var id in entered) bw.Write(id);
            bw.Write(left.Count);
            foreach (var id in left) bw.Write(id);
            transport.Send(peerId, ms.ToArray(), 1, DeliveryMode.ReliableOrdered);
        }

        internal static void HandleInterestWire(BinaryReader br)
        {
            try
            {
                int enterCount = br.ReadInt32();
                var entered = new List<uint>(Math.Max(0, enterCount));
                for (int i = 0; i < enterCount; i++)
                    entered.Add(br.ReadUInt32());
                int leaveCount = br.ReadInt32();
                var left = new List<uint>(Math.Max(0, leaveCount));
                for (int i = 0; i < leaveCount; i++)
                    left.Add(br.ReadUInt32());

                foreach (var id in left)
                {
                    if (!NetworkManager.NetworkedObjects.TryGetValue(id, out var identity)) continue;
                    if (identity.AlwaysReplicate || identity.IsLocalPlayer) continue;
                    if (_clientHiddenByInterest.Add(id))
                        TrySetEnabled(identity, false);
                }
                foreach (var id in entered)
                {
                    if (!NetworkManager.NetworkedObjects.TryGetValue(id, out var identity)) continue;
                    if (_clientHiddenByInterest.Remove(id))
                        TrySetEnabled(identity, true);
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[NetworkInterest] Interest wire: {ex.Message}");
            }
        }
    }
}
