#nullable enable
using System;
using System.Collections.Generic;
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
        static bool _ownsFilter;
        static bool _clientVisibility;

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
        public static void Clear()
        {
            RestoreClientVisibility();
            _peerObservers.Clear();
            DefaultRadius = 150f;
            ReplicationLayerMask = -1;
            _clientVisibility = false;
            if (_ownsFilter)
            {
                NetworkManager.ShouldReplicateToPeer = null;
                _ownsFilter = false;
            }
        }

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
    }
}
