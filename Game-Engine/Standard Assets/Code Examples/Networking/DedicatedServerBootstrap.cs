#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Networking;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Drop-on-scene dedicated / listen-server bootstrap — starts <see cref="NetworkJoinFlow.Host"/>,
    /// optional LAN advertise, session/security/interest settings, without the Server Host UI canvas.
    /// Prefer this (or <c>Engine.Player --dedicated</c>) for headless hosts.
    /// </summary>
    [ComponentCategory("Samples/Networking")]
    public sealed class DedicatedServerBootstrap : Behavior
    {
        [Persist] public int Port { get; set; } = 7777;
        [Persist] public bool AutoStartOnPlay { get; set; } = true;
        [Persist] public string PlaySceneName { get; set; } = "";
        [Persist] public bool RequireClientReady { get; set; }
        [Persist] public float ReconnectGraceSeconds { get; set; } = 30f;
        [Persist] public int MaxPlayers { get; set; } = 8;
        [Persist] public bool AdvertiseLan { get; set; } = true;
        [Persist] public string LanGameName { get; set; } = "Game Server";
        [Persist] public string SharedSecret { get; set; } = "";
        [Persist] public bool EnableInterestFilter { get; set; }
        [Persist] public float InterestRadius { get; set; } = 150f;
        [Persist] public bool EnableHostMigration { get; set; }
        [Persist] public bool DespawnOwnedOnDisconnect { get; set; } = true;

        LanDiscovery? _lan;

        public override void Start()
        {
            if (!AutoStartOnPlay || NetworkManager.IsActive)
                return;
            TryStart();
        }

        public override void Update()
        {
            _lan?.Update();
        }

        public override void OnDestroy()
        {
            StopLan();
            if (NetworkManager.IsServer)
                NetworkJoinFlow.Leave();
        }

        /// <summary>Start hosting with the configured options.</summary>
        public void TryStart()
        {
            if (NetworkManager.IsActive)
            {
                Log.Warning("[DedicatedServerBootstrap] Networking already active.");
                return;
            }

            if (!string.IsNullOrWhiteSpace(SharedSecret))
                NetworkSecurity.SharedSecret = SharedSecret.Trim();
            else
                NetworkSecurity.Clear();

            NetworkManager.MaxPlayers = Math.Max(0, MaxPlayers);
            NetworkManager.ReconnectGraceSeconds = Math.Max(0f, ReconnectGraceSeconds);
            NetworkManager.DespawnOwnedRuntimeSpawnsOnDisconnect = DespawnOwnedOnDisconnect;
            NetworkHostMigration.Enabled = EnableHostMigration;

            if (EnableInterestFilter)
            {
                NetworkInterest.EnableDistanceFilter(InterestRadius);
                NetworkInterest.EnableClientVisibility();
                NetworkInterest.EnableAoiEnterLeave();
            }

            string? scene = string.IsNullOrWhiteSpace(PlaySceneName) ? null : PlaySceneName.Trim();
            NetworkJoinFlow.Host(Port, scene, RequireClientReady);

            if (AdvertiseLan)
            {
                _lan ??= new LanDiscovery();
                _lan.Advertise(
                    string.IsNullOrWhiteSpace(LanGameName) ? "Game Server" : LanGameName.Trim(),
                    Port,
                    players: 1,
                    maxPlayers: MaxPlayers > 0 ? MaxPlayers : 8,
                    scene: scene ?? "");
            }

            Log.Info($"[DedicatedServerBootstrap] Hosting on UDP {Port} scene='{scene}' maxPlayers={MaxPlayers}.");
        }

        void StopLan()
        {
            _lan?.Dispose();
            _lan = null;
        }
    }
}
