#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Networking;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Server spawns a registered player prefab when a peer connects (or becomes ready).
    /// Clients must register the same <see cref="PrefabKey"/> before join so spawn replication works.
    /// Prefer <see cref="PrefabAssetPath"/> pointing at <c>NetworkPlayer.prefab</c> (no <see cref="NetworkIdentity"/> —
    /// <see cref="NetworkManager.ServerSpawn"/> adds it).
    /// </summary>
    [ComponentCategory("Samples/Networking")]
    public sealed class NetworkPlayerSpawner : Behavior
    {
        public const string DefaultPrefabKey = "player";
        public const string DefaultPrefabAssetPath = "Assets/Standard Assets/Prefabs/Networking/NetworkPlayer.prefab";

        [Persist] public string PrefabKey { get; set; } = DefaultPrefabKey;

        /// <summary>
        /// Optional project-relative <c>.prefab</c> used as the spawn factory.
        /// When empty, falls back to <see cref="CreateDefaultPlayer"/> if <see cref="RegisterDefaultFactory"/> is true.
        /// </summary>
        [Persist] public string PrefabAssetPath { get; set; } = DefaultPrefabAssetPath;

        [Persist] public bool RegisterDefaultFactory { get; set; } = true;
        [Persist] public bool SpawnOnConnect { get; set; } = true;
        [Persist] public bool SpawnOnReady { get; set; }
        [Persist] public bool DespawnOnDisconnect { get; set; } = true;
        [Persist] public float SpawnSpacing { get; set; } = 2f;
        [Persist] public Vector3 SpawnOrigin { get; set; } = new Vector3(0, 1, 0);

        readonly Dictionary<int, uint> _peerToNetId = new();
        Action<NetworkPeer>? _connected;
        Action<NetworkPeer, string>? _disconnected;
        Action<int, bool>? _ready;

        public override void Awake()
        {
            if (!RegisterDefaultFactory) return;

            if (!string.IsNullOrWhiteSpace(PrefabAssetPath))
                NetworkManager.RegisterSpawnPrefab(PrefabKey, () => CreateFromPrefabAsset(PrefabAssetPath));
            else
                NetworkManager.RegisterSpawnPrefab(PrefabKey, CreateDefaultPlayer);
        }

        public override void Start()
        {
            if (DespawnOnDisconnect)
                NetworkManager.DespawnOwnedRuntimeSpawnsOnDisconnect = true;

            _connected = OnPeerConnected;
            _disconnected = OnPeerDisconnected;
            _ready = OnPeerReady;
            NetworkManager.OnPlayerConnected += _connected;
            NetworkManager.OnPlayerDisconnected += _disconnected;
            NetworkManager.OnPeerReadyChanged += _ready;
        }

        public override void OnDestroy()
        {
            if (_connected != null) NetworkManager.OnPlayerConnected -= _connected;
            if (_disconnected != null) NetworkManager.OnPlayerDisconnected -= _disconnected;
            if (_ready != null) NetworkManager.OnPeerReadyChanged -= _ready;
        }

        void OnPeerConnected(NetworkPeer peer)
        {
            if (!NetworkManager.IsServer || !SpawnOnConnect || SpawnOnReady)
                return;
            // Listen-server: peer 0 is the host endpoint bookkeeping — only spawn for remote clients.
            if (peer.PeerId <= 0)
                return;
            TrySpawnFor(peer.PeerId);
        }

        void OnPeerReady(int peerId, bool ready)
        {
            if (!NetworkManager.IsServer || !SpawnOnReady || !ready)
                return;
            if (peerId <= 0) return;
            TrySpawnFor(peerId);
        }

        void OnPeerDisconnected(NetworkPeer peer, string reason)
        {
            _peerToNetId.Remove(peer.PeerId);
        }

        void TrySpawnFor(int peerId)
        {
            if (_peerToNetId.ContainsKey(peerId))
                return;

            int index = _peerToNetId.Count;
            var origin = SpawnOrigin ?? new Vector3(0, 1, 0);
            var pos = new Vector3(
                origin.X + index * SpawnSpacing,
                origin.Y,
                origin.Z);
            var rot = new Vector3(0, 0, 0);
            var scale = new Vector3(1, 1, 1);

            var ni = NetworkManager.ServerSpawn(PrefabKey, pos, rot, scale, ownerPeerId: peerId);
            if (ni == null)
            {
                Log.Warning($"[NetworkPlayerSpawner] ServerSpawn failed for peer {peerId} key '{PrefabKey}'.");
                return;
            }

            ni.IsLocalPlayer = false;
            _peerToNetId[peerId] = ni.NetworkId;
            Log.Info($"[NetworkPlayerSpawner] Spawned '{PrefabKey}' netId={ni.NetworkId} for peer {peerId}.");
        }

        /// <summary>
        /// Build from a shipped/project prefab without adding it to the scene
        /// (<see cref="NetworkManager.ServerSpawn"/> / client spawn will <see cref="SceneService.Add"/>).
        /// Strips any baked <see cref="NetworkIdentity"/>.
        /// </summary>
        public static GameObject CreateFromPrefabAsset(string relativePath)
        {
            foreach (var candidate in PrefabPathCandidates(relativePath))
            {
                try
                {
                    var prefab = Prefab.Load(candidate);
                    if (prefab == null || string.IsNullOrEmpty(prefab.SerializedData))
                        continue;
                    var go = SceneSerialization.DeserializeGameObjectFromJson(prefab.SerializedData);
                    if (go == null) continue;
                    Prefab.Unpack(go);
                    StripNetworkIdentity(go);
                    if (string.IsNullOrWhiteSpace(go.Tag))
                        go.Tag = "Player";
                    return go;
                }
                catch (Exception ex)
                {
                    Log.Warning($"[NetworkPlayerSpawner] Prefab load failed '{candidate}': {ex.Message}");
                }
            }

            Log.Warning($"[NetworkPlayerSpawner] Falling back to CreateDefaultPlayer for '{relativePath}'.");
            return CreateDefaultPlayer();
        }

        static IEnumerable<string> PrefabPathCandidates(string relativePath)
        {
            string p = relativePath?.Trim() ?? "";
            if (p.Length == 0) yield break;
            yield return p;
            // Engine tree vs project copy after Include Standard Assets
            if (p.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                yield return p["Assets/".Length..];
            else if (!p.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                yield return "Assets/" + p.TrimStart('/', '\\');
            if (p.Contains("Standard Assets/", StringComparison.OrdinalIgnoreCase)
                && !p.Contains("Assets/Standard Assets/", StringComparison.OrdinalIgnoreCase))
                yield return "Assets/" + p.TrimStart('/', '\\');
        }

        /// <summary>Minimal networked player: empty GO + NetworkTransform + optional Health/SyncVars.</summary>
        public static GameObject CreateDefaultPlayer()
        {
            var go = new GameObject("Player");
            go.Tag = "Player";
            go.AddBehavior(new NetworkTransform());
            go.AddBehavior(new NetworkSyncVars());
            go.AddBehavior(new NetworkedHealth());
            TryAddSampleHealth(go);
            return go;
        }

        static void StripNetworkIdentity(GameObject go)
        {
            var list = go.Behaviors.OfType<NetworkIdentity>().ToList();
            foreach (var ni in list)
                go.RemoveBehavior(ni);
        }

        static void TryAddSampleHealth(GameObject go)
        {
            try
            {
                var t = Type.GetType("Health, Game_Engine")
                    ?? AppDomain.CurrentDomain.GetAssemblies()
                        .Select(a => a.GetType("Health", throwOnError: false))
                        .FirstOrDefault(x => x != null);
                if (t == null) return;
                if (Activator.CreateInstance(t) is Behavior health)
                    go.AddBehavior(health);
            }
            catch
            {
                // Sample Health may be absent in slim player packages.
            }
        }
    }
}
