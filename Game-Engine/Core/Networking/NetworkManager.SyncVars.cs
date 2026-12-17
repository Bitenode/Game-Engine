#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Game_Engine.Core.Component;

namespace Game_Engine.Core.Networking
{
    public static partial class NetworkManager
    {
        static readonly HashSet<uint> _dirtySyncVarNetIds = new();

        static void ResetSyncVarState() => _dirtySyncVarNetIds.Clear();

        /// <summary>Called by <see cref="NetworkSyncVars"/> when a key changes on an authoritative peer.</summary>
        public static void NotifySyncVarsDirty(NetworkIdentity identity)
        {
            if (identity == null) return;
            if (!IsServer && !(IsClient && identity.HasAuthority)) return;
            _dirtySyncVarNetIds.Add(identity.NetworkId);
        }

        static void FlushDirtySyncVars()
        {
            if (_transport == null || _dirtySyncVarNetIds.Count == 0) return;

            var ids = new List<uint>(_dirtySyncVarNetIds);
            _dirtySyncVarNetIds.Clear();

            foreach (var netId in ids)
            {
                if (!_networkedObjects.TryGetValue(netId, out var identity)) continue;
                var bag = identity.gameObject?.Behaviors.OfType<NetworkSyncVars>().FirstOrDefault();
                if (bag == null || !bag.HasDirty) continue;

                using var ms = new MemoryStream();
                using var bw = new BinaryWriter(ms, Encoding.UTF8);
                bw.Write((byte)NetMessageType.SyncVars);
                bw.Write(netId);
                bag.WriteDirty(bw);
                var bytes = ms.ToArray();

                if (IsServer)
                    _transport.SendToAll(bytes, 1, DeliveryMode.ReliableOrdered);
                else if (IsClient)
                    _transport.Send(0, bytes, 1, DeliveryMode.ReliableOrdered);
            }
        }

        /// <summary>Server: send the full sync-var bag for one object (e.g. late join).</summary>
        public static void ServerSendSyncVarsSnapshot(int peerId, uint netId)
        {
            if (!IsServer || _transport == null) return;
            if (!_networkedObjects.TryGetValue(netId, out var identity)) return;
            var bag = identity.gameObject?.Behaviors.OfType<NetworkSyncVars>().FirstOrDefault();
            if (bag == null) return;

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write((byte)NetMessageType.SyncVars);
            bw.Write(netId);
            bag.WriteAll(bw);
            _transport.Send(peerId, ms.ToArray(), 1, DeliveryMode.ReliableOrdered);
        }

        static void HandleSyncVarsMessage(int fromPeerId, byte[] rawPacket, BinaryReader br)
        {
            try
            {
                uint netId = br.ReadUInt32();
                if (!_networkedObjects.TryGetValue(netId, out var identity)) return;
                var bag = identity.gameObject?.Behaviors.OfType<NetworkSyncVars>().FirstOrDefault();
                if (bag == null) return;

                if (IsServer)
                {
                    if (identity.OwnerPeerId != fromPeerId && fromPeerId != 0)
                        return;
                    bag.ReadApply(br, force: true);
                    // Rebroadcast the same reliable payload to everyone (including originator is fine).
                    _transport?.SendToAll(rawPacket, 1, DeliveryMode.ReliableOrdered);
                    return;
                }

                if (IsClient)
                    bag.ReadApply(br, force: false);
            }
            catch (Exception ex)
            {
                Log.Warning($"[Network] SyncVars error: {ex.Message}");
            }
        }
    }
}
