#nullable enable
using System.IO;
using System.Text;
using Game_Engine.Core.Component;

namespace Game_Engine.Core.Networking
{
    public static partial class NetworkManager
    {
        /// <summary>
        /// Server-only: assign <see cref="NetworkIdentity.OwnerPeerId"/> and notify all peers (reliable).
        /// Clients update ownership and refresh <see cref="NetworkIdentity.IsLocalPlayer"/> for the local peer.
        /// </summary>
        public static bool ServerTransferOwnership(NetworkIdentity? identity, int newOwnerPeerId)
        {
            if (!IsServer || _transport == null || identity == null)
                return false;
            if (!_networkedObjects.TryGetValue(identity.NetworkId, out var reg) || !ReferenceEquals(reg, identity))
            {
                Log.Warning("[Network] TransferOwnership: identity is not registered");
                return false;
            }

            identity.OwnerPeerId = newOwnerPeerId;
            ApplyLocalPlayerFlag(identity);
            BroadcastOwnership(identity.NetworkId, newOwnerPeerId);
            BroadcastReliableStateSnapshotFor(identity.NetworkId);
            return true;
        }

        static void BroadcastOwnership(uint netId, int ownerPeerId)
        {
            if (_transport == null) return;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write((byte)NetMessageType.Ownership);
            bw.Write(netId);
            bw.Write(ownerPeerId);
            _transport.SendToAll(ms.ToArray(), 1, DeliveryMode.ReliableOrdered);
        }

        static void HandleOwnershipMessage(BinaryReader br)
        {
            try
            {
                uint netId = br.ReadUInt32();
                int ownerPeerId = br.ReadInt32();
                if (!_networkedObjects.TryGetValue(netId, out var identity))
                    return;
                identity.OwnerPeerId = ownerPeerId;
                ApplyLocalPlayerFlag(identity);
            }
            catch (System.Exception ex)
            {
                Log.Warning($"[Network] Ownership message error: {ex.Message}");
            }
        }

        static void ApplyLocalPlayerFlag(NetworkIdentity identity)
        {
            int local = LocalPeerId;
            if (local < 0) return;
            // Only force IsLocalPlayer on when ownership matches; never clear a designer-authored
            // local-player flag on the host's own avatar unless ownership moved away.
            if (identity.OwnerPeerId == local)
                identity.IsLocalPlayer = true;
            else if (identity.IsLocalPlayer && identity.OwnerPeerId != local && identity.OwnerPeerId != -1)
                identity.IsLocalPlayer = false;
        }
    }
}
