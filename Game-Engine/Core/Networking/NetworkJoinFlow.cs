#nullable enable
using System;
using Game_Engine.Core;

namespace Game_Engine.Core.Networking
{
    /// <summary>
    /// High-level host/join helpers: start transport, load gameplay scene after connect, mark ready.
    /// Does not replace menu controllers — call from UI or boot scripts.
    /// </summary>
    public static class NetworkJoinFlow
    {
        static Action<NetworkPeer>? _clientConnectedHook;
        static Action<string, string, bool>? _sessionHook;
        static string? _pendingPlayScene;
        static bool _autoReady;
        static bool _sceneLoadStarted;

        /// <summary>
        /// Start a listen server. Optionally set <see cref="NetworkManager.ExpectedSceneName"/> /
        /// <see cref="NetworkManager.RequireClientReady"/> / <see cref="NetworkManager.ReconnectGraceSeconds"/> first.
        /// </summary>
        public static void Host(int port = 7777, string? playScene = null, bool requireClientReady = false)
        {
            if (!string.IsNullOrWhiteSpace(playScene))
                NetworkManager.ExpectedSceneName = playScene.Trim();
            NetworkManager.RequireClientReady = requireClientReady;
            NetworkManager.StartServer(port);
            if (!string.IsNullOrWhiteSpace(playScene) && !SceneManager.IsSceneLoaded(playScene))
                SceneManager.LoadScene(playScene);
        }

        /// <summary>
        /// Connect as client. When <paramref name="playScene"/> is set, loads that scene after
        /// <see cref="NetworkManager.OnPlayerConnected"/>, then optionally sends ready.
        /// If <paramref name="playScene"/> is null, waits for <see cref="NetworkManager.OnSessionAssigned"/>
        /// and loads <see cref="NetworkManager.ExpectedSceneName"/> when the server provides one.
        /// Pass <paramref name="reclaimToken"/> (or set <see cref="NetworkManager.SetPendingReconnectClaim"/>)
        /// to reclaim ownership after a disconnect within the server grace window.
        /// </summary>
        public static void Join(
            string host = "127.0.0.1",
            int port = 7777,
            string? playScene = null,
            bool sendReadyAfterSceneLoad = true,
            string? reclaimToken = null)
        {
            ClearClientHooks();
            _pendingPlayScene = string.IsNullOrWhiteSpace(playScene) ? null : playScene.Trim();
            _autoReady = sendReadyAfterSceneLoad;
            _sceneLoadStarted = false;

            if (!string.IsNullOrWhiteSpace(reclaimToken))
                NetworkManager.SetPendingReconnectClaim(reclaimToken);

            _clientConnectedHook = OnClientConnected;
            NetworkManager.OnPlayerConnected += _clientConnectedHook;
            _sessionHook = OnSessionAssigned;
            NetworkManager.OnSessionAssigned += _sessionHook;

            NetworkManager.StartClient(host, port);
        }

        /// <summary>Stop networking and clear join hooks.</summary>
        public static void Leave()
        {
            ClearClientHooks();
            NetworkManager.Stop();
        }

        static void OnClientConnected(NetworkPeer peer)
        {
            if (!NetworkManager.IsClient) return;
            TryLoadPlayScene(_pendingPlayScene);
        }

        static void OnSessionAssigned(string token, string expectedScene, bool requireReady)
        {
            if (!NetworkManager.IsClient) return;
            if (_sceneLoadStarted) return;
            if (string.IsNullOrWhiteSpace(_pendingPlayScene) && !string.IsNullOrWhiteSpace(expectedScene))
                TryLoadPlayScene(expectedScene);
            else if (_sceneLoadStarted == false && string.IsNullOrWhiteSpace(_pendingPlayScene) && string.IsNullOrWhiteSpace(expectedScene))
            {
                if (_autoReady && !requireReady)
                    NetworkManager.SendClientReady(SceneManager.CurrentSceneName);
                ClearClientHooks();
            }
        }

        static void TryLoadPlayScene(string? scene)
        {
            if (_sceneLoadStarted) return;
            if (string.IsNullOrWhiteSpace(scene)) return;
            _sceneLoadStarted = true;

            if (!SceneManager.IsSceneLoaded(scene))
            {
                void OnLoaded(string loaded)
                {
                    SceneManager.SceneLoaded -= OnLoaded;
                    if (_autoReady)
                        NetworkManager.SendClientReady(loaded);
                    ClearClientHooks();
                }
                SceneManager.SceneLoaded += OnLoaded;
                SceneManager.LoadScene(scene);
            }
            else
            {
                if (_autoReady)
                    NetworkManager.SendClientReady(SceneManager.CurrentSceneName);
                ClearClientHooks();
            }
        }

        static void ClearClientHooks()
        {
            if (_clientConnectedHook != null)
            {
                NetworkManager.OnPlayerConnected -= _clientConnectedHook;
                _clientConnectedHook = null;
            }
            if (_sessionHook != null)
            {
                NetworkManager.OnSessionAssigned -= _sessionHook;
                _sessionHook = null;
            }
            _pendingPlayScene = null;
        }
    }
}
